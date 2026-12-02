using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Squirrel.Persistence.EfCore.Postgres;

internal sealed class PostgresAdvisoryLock<TContext>(
    TContext dbContext,
    ILogger<PostgresAdvisoryLock<TContext>> logger
) : IDisposable, IAsyncDisposable
    where TContext : DbContext
{
    private readonly TContext _dbContext = dbContext;
    private readonly ILogger<PostgresAdvisoryLock<TContext>> _logger = logger;
    private NpgsqlConnection? _connection;
    private bool _disposed;

    public async ValueTask<bool> AcquireAsync(string lockKey, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var activity = ActivitySourceProvider.Current?.StartActivity($"Acquiring advisory lock: {lockKey}");
        
        try
        {
            var connectionString = _dbContext.Database.GetConnectionString();
            if (string.IsNullOrEmpty(connectionString))
            {
                _logger.LogWarning("Connection string is null or empty, cannot acquire advisory lock");
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "Connection string is null or empty");
                return false;
            }

            // Get or create a connection with the same connection string
            _connection = new NpgsqlConnection(connectionString);
            await _connection.OpenAsync(cancellationToken);

            // Use pg_try_advisory_lock with a hashed key
            // PostgreSQL advisory locks use 64-bit keys, so we hash the string
            var lockId = HashStringToInt64(lockKey);
            
            // Use pg_try_advisory_lock for non-blocking attempt with timeout
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT pg_try_advisory_lock(@lockId)";
            cmd.Parameters.AddWithValue("lockId", lockId);
            
            var result = await cmd.ExecuteScalarAsync(cancellationToken) as bool?;
            
            if (result == true)
            {
                _logger.LogDebug("Successfully acquired advisory lock for key: {LockKey}", lockKey);
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
                return true;
            }
            
            _logger.LogDebug("Failed to acquire advisory lock for key: {LockKey}", lockKey);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "Lock acquisition failed");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error acquiring advisory lock for key: {LockKey}", lockKey);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }

    public async ValueTask ReleaseAsync()
    {
        if (_connection is null) return;

        var activity = ActivitySourceProvider.Current?.StartActivity("Releasing advisory lock");
        
        try
        {
            var lockId = HashStringToInt64("migration_" + typeof(TContext).Name);
            
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT pg_advisory_unlock(@lockId)";
            cmd.Parameters.AddWithValue("lockId", lockId);
            
            await cmd.ExecuteScalarAsync();
            _logger.LogDebug("Released advisory lock");
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error releasing advisory lock");
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
            throw;
        }
        finally
        {
            await DisposeAsync();
        }
    }

    private static long HashStringToInt64(string key)
    {
        // Simple hash function to convert string to 64-bit integer
        // Uses FNV-1a hash algorithm variant for consistent results
        unchecked
        {
            ulong hash = 14695981039346656837UL; // FNV offset basis
            foreach (var c in key)
            {
                hash ^= c;
                hash *= 1099511628211UL; // FNV prime
            }
            // PostgreSQL advisory locks use signed 64-bit integers
            // Return as-is (can be negative, PostgreSQL accepts it)
            return (long)hash;
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _connection?.Dispose();
            _disposed = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
            }
            _disposed = true;
        }
    }
}

internal static class ActivitySourceProvider
{
    private static readonly ActivitySource? _activitySource = new("DbMigrations");
    public static ActivitySource? Current => _activitySource;
}