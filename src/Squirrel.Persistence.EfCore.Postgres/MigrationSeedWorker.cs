using System.Diagnostics;
using Squirrel.Abstractions.Persistence;
using Squirrel.Core.Diagnostics.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Squirrel.Persistence.EfCore.Postgres;

// - Using IHostedService for fixing the problem for running this worker in the background with BackgroundService and running late. using IHostedService, we are ensuring our hosted-service executed before ServiceProvider resolve in the tests.
// - Doing migration and seeding during startup can slow down the startup, but that's often an intentional and acceptable tradeoff for ensuring application correctness and stability. A slightly slower startup is better than a fast crash or corrupt data.
// - If our app starts before the DB schema is up to date, it might crash or behave unpredictably, and the app might serve requests before migration finishes.
// - Benefits of Separating Migration/Seeding into a Worker: Keeps Program.cs clean, reusability with injecting different DbContexts and seed functions via DI, easier to test isolated migration behavior if we want,
// - Distributed lock prevents race conditions when multiple instances start simultaneously and attempt migrations concurrently.
// Medallion - distributed locking library for .NET
public class MigrationSeedWorker<TContext>(
    IServiceProvider serviceProvider,
    ILogger<MigrationSeedWorker<TContext>> logger
) : IHostedService, IAsyncDisposable
    where TContext : DbContext
{
    private readonly ILogger<MigrationSeedWorker<TContext>> _logger = logger;
    private static readonly ActivitySource ActivitySource = new(MigrationExtensions.ActivitySourceName);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();
        var scopeServiceProvider = scope.ServiceProvider;
        var seeder = scopeServiceProvider.GetRequiredService<IDataSeeder<TContext>>();
        var context = scopeServiceProvider.GetRequiredService<TContext>();

        using Activity? activity = ActivitySource.StartActivity($"Migration operation {typeof(TContext).Name}");

        try
        {
            _logger.LogInformation("Migrating database associated with context {DbContextName}", typeof(TContext).Name);

            // Medallion - distributed locking to prevent race conditions
            var lockKey = $"migration_{typeof(TContext).Name}";
            var lockTimeout = TimeSpan.FromMinutes(5);
            
            // Use Postgres advisory lock for distributed locking
            await using var advisoryLock = new PostgresAdvisoryLock<TContext>(context, 
                scopeServiceProvider.GetRequiredService<ILogger<PostgresAdvisoryLock<TContext>>>());
            
            var acquired = await advisoryLock.AcquireAsync(lockKey, lockTimeout, cancellationToken);
            if (!acquired)
            {
                _logger.LogWarning("Could not acquire advisory lock for {LockKey} within timeout, another instance may be running migrations", lockKey);
                activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, "Lock acquisition timeout");
                return;
            }

            var strategy = context.Database.CreateExecutionStrategy();

            await strategy.ExecuteAsync(async () =>
            {
                using Activity? innerActivity = ActivitySource.StartActivity($"Executing migration with lock {lockKey}");
                await ExecuteAsync(seeder, context, cancellationToken);
            });
            
            _logger.LogInformation("Successfully acquired and released advisory lock for {LockKey}", lockKey);
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Ok);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "An error occurred while migrating the database used on context {DbContextName}",
                typeof(TContext).Name
            );

            activity?.SetExceptionTags(ex);

            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private static async Task ExecuteAsync<TContext>(IDataSeeder<TContext> seeder, TContext context, CancellationToken cancellationToken)
        where TContext : DbContext
    {
        using var activity = ActivitySource.StartActivity($"Migrating {typeof(TContext).Name}");

        try
        {
            await context.Database.MigrateAsync(cancellationToken);
            await seeder.SeedAsync(context, cancellationToken);
        }
        catch (Exception ex)
        {
            activity?.SetExceptionTags(ex);

            throw;
        }
    }

    public ValueTask DisposeAsync() => default;
}