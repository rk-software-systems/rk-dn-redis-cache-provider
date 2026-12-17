using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using RKSoftware.Packages.Caching.Implementation;
using RKSoftware.Packages.Caching.Infrastructure;
using StackExchange.Redis;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RKSoftware.Packages.Caching.Tests
{
    [TestClass]
    public class ConnectionProviderTest
    {
        /// <summary>
        /// Upper bound for anything that is expected to happen. Only a broken test run waits this long.
        /// </summary>
        private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long a caller is observed to be sure that it stays blocked.
        /// </summary>
        private static readonly TimeSpan _blockedObservation = TimeSpan.FromMilliseconds(500);

        private static RedisConnectionProvider GetConnectionProvider(int poolSize = 3,
            Func<string, IConnectionMultiplexer>? connect = null)
        {
            var loggerMockProvider = new Mock<ILogger<RedisConnectionProvider>>();

            var settingsMock = new Mock<IOptions<RedisCacheSettings>>();
            settingsMock.Setup(x => x.Value).Returns(new RedisCacheSettings
            {
                SyncTimeout = 5000,
                ConnectionMultiplexerPoolSize = poolSize,
                DefaultCacheDuration = 3600,
                GlobalCacheKey = "RK.Redis",
                RedisUrl = "sentinel.master:26379,serviceName=rk_redis_master",
                Password = "1234567"
            });

            return new RedisConnectionProvider(settingsMock.Object,
                loggerMockProvider.Object)
            {
                Connect = connect ?? (_ => throw new InvalidOperationException("Unexpected connect call."))
            };
        }

        // A dedicated thread per caller, so that blocked callers cannot starve the thread pool.
        private static Task<T> RunOnThread<T>(Func<T> action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static Task RunOnThread(Action action) =>
            Task.Factory.StartNew(action, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        private static void WaitForSignal(WaitHandle signal, string description) =>
            Assert.IsTrue(signal.WaitOne(_timeout), $"Timed out waiting until {description}.");

        private static void AssertBlocked(Task caller, string description)
        {
            // WaitAny does not rethrow, so a caller that failed is reported by the assertion
            var isFinished = Task.WaitAny([caller], _blockedObservation) != -1;
            Assert.IsFalse(isFinished, $"{description} Caller status: {caller.Status}, exception: {caller.Exception?.InnerException}");
        }

        [TestMethod]
        public void TestDisposingWithNoMultiplexers()
        {
            var provider = GetConnectionProvider();
            provider.Dispose();
        }

        [TestMethod]
        [DataRow(1, 1)]
        [DataRow(3, 1)]
        [DataRow(3, 3)]
        public async Task TestSecondCallerWaitsWhileFirstIsConnecting(int poolSize, int heldConnect)
        {
            using var connectEntered = new ManualResetEvent(false);
            using var connectReleased = new ManualResetEvent(false);
            using var secondStarted = new ManualResetEvent(false);
            var connectCount = 0;

            using var provider = GetConnectionProvider(poolSize, _ =>
            {
                if (Interlocked.Increment(ref connectCount) == heldConnect)
                {
                    connectEntered.Set();
                    WaitForSignal(connectReleased, "the connect call is released");
                }

                return new Mock<IConnectionMultiplexer>().Object;
            });

            var first = RunOnThread(provider.GetConnection);
            Task<IConnectionMultiplexer> second;
            try
            {
                WaitForSignal(connectEntered, "the first caller is inside the connect call");

                second = RunOnThread(() =>
                {
                    secondStarted.Set();
                    return provider.GetConnection();
                });
                WaitForSignal(secondStarted, "the second caller is started");

                AssertBlocked(second, "The second caller has to wait for the first one.");
            }
            finally
            {
                connectReleased.Set();
            }

            var multiplexers = await Task.WhenAll(first, second).WaitAsync(_timeout);

            Assert.IsNotNull(multiplexers[0]);
            Assert.IsNotNull(multiplexers[1]);
            Assert.AreEqual(poolSize, connectCount);
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(3)]
        public async Task TestConcurrentFirstCallsOpenOnePool(int poolSize)
        {
            const int callerCount = 8;
            using var callersReady = new CountdownEvent(callerCount);
            var connectCount = 0;

            using var provider = GetConnectionProvider(poolSize, _ =>
            {
                Interlocked.Increment(ref connectCount);

                // the pool is not complete before every caller is about to ask for a connection
                WaitForSignal(callersReady.WaitHandle, "all callers are started");
                return new Mock<IConnectionMultiplexer>().Object;
            });

            var callers = Enumerable.Range(0, callerCount)
                .Select(_ => RunOnThread(() =>
                {
                    callersReady.Signal();
                    return provider.GetConnection();
                }))
                .ToArray();

            var multiplexers = await Task.WhenAll(callers).WaitAsync(_timeout);

            foreach (var multiplexer in multiplexers)
            {
                Assert.IsNotNull(multiplexer);
            }

            Assert.AreEqual(poolSize, connectCount);
        }

        [TestMethod]
        public void TestFailedConnectDisposesOpenedMultiplexersAndNextCallRetries()
        {
            var connectError = new RedisException("Test connect error");
            var opened = new List<Mock<IConnectionMultiplexer>>();
            var connectCount = 0;

            using var provider = GetConnectionProvider(3, _ =>
            {
                if (++connectCount == 3)
                {
                    throw connectError;
                }

                var multiplexer = new Mock<IConnectionMultiplexer>();
                opened.Add(multiplexer);
                return multiplexer.Object;
            });

            var thrown = Assert.ThrowsExactly<RedisException>(() => provider.GetConnection());

            Assert.AreSame(connectError, thrown);
            Assert.HasCount(2, opened);
            foreach (var multiplexer in opened)
            {
                multiplexer.Verify(x => x.Dispose(), Times.Once);
            }

            opened.Clear();
            var connection = provider.GetConnection();

            Assert.HasCount(3, opened);
            Assert.IsTrue(opened.Any(x => ReferenceEquals(x.Object, connection)));
            foreach (var multiplexer in opened)
            {
                multiplexer.Verify(x => x.Dispose(), Times.Never);
            }
        }

        [TestMethod]
        public async Task TestConcurrentDisposalsCloseThePoolOnce()
        {
            using var closeEntered = new ManualResetEvent(false);
            using var closeReleased = new ManualResetEvent(false);
            var multiplexer = new Mock<IConnectionMultiplexer>();
            multiplexer.Setup(x => x.Close(It.IsAny<bool>())).Callback(() =>
            {
                closeEntered.Set();
                WaitForSignal(closeReleased, "the close call is released");
            });

            using var provider = GetConnectionProvider(1, _ => multiplexer.Object);
            provider.GetConnection();

            var first = RunOnThread(provider.Dispose);
            Task second;
            try
            {
                WaitForSignal(closeEntered, "the first disposal is closing the pool");

                second = RunOnThread(provider.Dispose);
                AssertBlocked(second, "The second disposal has to wait for the first one.");
            }
            finally
            {
                closeReleased.Set();
            }

            await Task.WhenAll(first, second).WaitAsync(_timeout);

            multiplexer.Verify(x => x.Close(It.IsAny<bool>()), Times.Once);
            multiplexer.Verify(x => x.Dispose(), Times.Once);
        }

        [TestMethod]
        public async Task TestDisposalDuringFirstConnectClosesThePool()
        {
            using var connectEntered = new ManualResetEvent(false);
            using var connectReleased = new ManualResetEvent(false);
            var multiplexer = new Mock<IConnectionMultiplexer>();

            using var provider = GetConnectionProvider(1, _ =>
            {
                connectEntered.Set();
                WaitForSignal(connectReleased, "the connect call is released");
                return multiplexer.Object;
            });

            var caller = RunOnThread(provider.GetConnection);
            Task disposal;
            try
            {
                WaitForSignal(connectEntered, "the caller is inside the connect call");

                disposal = RunOnThread(provider.Dispose);
                AssertBlocked(disposal, "The disposal has to wait for the pool that is being opened.");
            }
            finally
            {
                connectReleased.Set();
            }

            await Task.WhenAll(caller, disposal).WaitAsync(_timeout);

            multiplexer.Verify(x => x.Dispose(), Times.Once);
        }
    }
}
