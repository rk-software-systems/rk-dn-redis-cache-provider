using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RKSoftware.Packages.Caching.Contract;
using RKSoftware.Packages.Caching.Infrastructure;
using StackExchange.Redis;
using System;
using System.Text;
using System.Linq;
using System.Threading;

namespace RKSoftware.Packages.Caching.Implementation
{
    /// <summary>
    /// Implementation of <see cref="IConnectionProvider"/>
    /// This class is used to manage Redis connections
    /// </summary>
    public class RedisConnectionProvider : IConnectionProvider
    {
        #region fields  

        private bool isDisposed;
        private IConnectionMultiplexer[]? _connectionMultiplexers;
        private readonly Lock _multiplexerInitLock = new Lock();
        private readonly RedisCacheSettings _redisCacheSettings;
        private readonly ILogger _logger;
        #endregion

        #region props  

        /// <summary>
        /// Opens a connection for the given options string, replaced in tests
        /// </summary>
        internal Func<string, IConnectionMultiplexer> Connect { get; init; } = options => ConnectionMultiplexer.Connect(options);

        /// <summary>
        /// This flag indicates if particular connection is Sentinel one
        /// it is used to determine if it is possible to use Redis replica fore read
        /// </summary>
        public bool IsSentinel { get; }

        /// <summary>
        /// Get read flags based on connection is Sentinel or not
        /// </summary>
        public CommandFlags ReadFlags => IsSentinel ? CommandFlags.DemandReplica : CommandFlags.None;

        /// <summary>
        /// Get write flags
        /// </summary>
        public CommandFlags WriteFlags => CommandFlags.FireAndForget | CommandFlags.DemandMaster;

        /// <summary>
        /// Get remove flags
        /// </summary>
        public CommandFlags RemoveFlags => CommandFlags.FireAndForget | CommandFlags.DemandMaster;
        #endregion

        #region ctors

        /// <summary>
        /// Initializes a new instance of the <see cref="RedisConnectionProvider"/> class.
        /// </summary>
        /// <param name="redisCacheSettingsAccessor">General Redis cache settings <see cref="RedisCacheSettings"/></param>
        /// <param name="logger">Logger <see cref="ILogger"/></param>
        public RedisConnectionProvider(IOptions<RedisCacheSettings> redisCacheSettingsAccessor,
            ILogger<RedisConnectionProvider> logger)
        {

            ArgumentNullException.ThrowIfNull(redisCacheSettingsAccessor);

            _redisCacheSettings = redisCacheSettingsAccessor.Value;
            _logger = logger;
            IsSentinel = _redisCacheSettings.RedisUrl
                .Contains("serviceName=", StringComparison.InvariantCultureIgnoreCase);
        }
        #endregion

        #region methods

        /// <summary>
        /// Get redis database connection multiplexer
        /// </summary>
        /// <returns>Redis database connection multiplexer <see cref="IConnectionMultiplexer"/></returns>
        public IConnectionMultiplexer GetConnection()
        {
            if (_connectionMultiplexers != null)
            {
                return GetConnectionMultiplexer();
            }

            lock (_multiplexerInitLock)
            {
#pragma warning disable CA1508 // Avoid dead conditional code
                if (_connectionMultiplexers != null)
                {
                    return GetConnectionMultiplexer();
                }
#pragma warning restore CA1508 // Avoid dead conditional code

                _logRedisConnectionOpeneningInformation(_logger, null);

                var multiplexerCount = _redisCacheSettings.ConnectionMultiplexerPoolSize ?? 1;
                var multiplexers = new IConnectionMultiplexer[multiplexerCount];

                try
                {
                    for (var i = 0; i < multiplexerCount; i++)
                    {
                        multiplexers[i] = Connect(GetOptionsString(_redisCacheSettings));
                    }

                    // assigned only when all are connected, as the field is read outside the lock
                    _connectionMultiplexers = multiplexers;
                }
                catch (Exception ex)
                {
                    _logRedisConnectionOpenError(_logger, ex);

                    // slots after the failed connect are still empty
                    foreach (var multiplexer in multiplexers)
                    {
                        multiplexer?.Dispose();
                    }

                    throw;
                }

                _logRedisConnectionOpenedInformation(_logger, null);
            }

            return GetConnectionMultiplexer();
        }

        #endregion

        #region helpers

        private IConnectionMultiplexer GetConnectionMultiplexer()
        {
            if (_connectionMultiplexers == null || _connectionMultiplexers.Length == 0)
            {
                throw new InvalidOperationException("Connection multiplexers are not initialized.");
            }

            if (_connectionMultiplexers.Length == 1)
            {
                return _connectionMultiplexers[0];
            }

            // there will be no null and more than one connection multiplexers, so we can use OrderBy to get the one with the least operation count
            return _connectionMultiplexers.OrderBy(x => x.OperationCount).FirstOrDefault()!;
        }

        private static string GetOptionsString(RedisCacheSettings settings)
        {
            var optionsStringBuilder = new StringBuilder($"{settings.RedisUrl.Trim()},abortConnect=false,allowAdmin=true");
            if (settings.SyncTimeout.HasValue)
            {
                optionsStringBuilder.Append($",syncTimeout=" + settings.SyncTimeout);
            }

            if (!string.IsNullOrEmpty(settings.Password?.Trim()))
            {
                optionsStringBuilder.Append($",password=" + settings.Password.Trim());
            }

            return optionsStringBuilder.ToString();
        }
        #endregion

        #region IDisposable

        /// <summary>
        /// <see cref="IDisposable"/> Dispose method implementation
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Dispose pattern implementation
        /// </summary>
        /// <param name="disposing">This flag indicates if managed resource are subject o be disposed</param>
        protected virtual void Dispose(bool disposing)
        {
            if (isDisposed)
            {
                return;
            }

            if (disposing)
            {
                lock (_multiplexerInitLock)
                {
                    if (_connectionMultiplexers != null)
                    {
                        foreach (var multiplexer in _connectionMultiplexers)
                        {
                            multiplexer.Close(true);
                            multiplexer.Dispose();
                        }

                        _connectionMultiplexers = null;
                    }
                }
            }

            isDisposed = true;
        }

        /// <summary>
        /// Finalizer
        /// </summary>
        ~RedisConnectionProvider()
        {
            Dispose(false);
        }
        #endregion

        #region logging

        private static readonly Action<ILogger, Exception?> _logRedisConnectionOpeneningInformation = LoggerMessage.Define(
           LogLevel.Information,
           LoggingConstants.RedisConnectionOpeneningInformation,
           LogMessageResource.RedisConnectionOpenening);

        private static readonly Action<ILogger, Exception?> _logRedisConnectionOpenError = LoggerMessage.Define(
            LogLevel.Error,
            LoggingConstants.RedisConnectionOpenError,
            LogMessageResource.RedisConnectionOpenError);

        private static readonly Action<ILogger, Exception?> _logRedisConnectionOpenedInformation = LoggerMessage.Define(
           LogLevel.Information,
           LoggingConstants.RedisConnectionOpenedInformation,
           LogMessageResource.RedisConnectionOpened);
        #endregion
    }
}
