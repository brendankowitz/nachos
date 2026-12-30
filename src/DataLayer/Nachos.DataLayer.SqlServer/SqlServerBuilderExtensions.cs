using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nachos.Abstractions.Schema;
using Nachos.Abstractions.Stores;
using Nachos.DataLayer.SqlServer;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.DataLayer.SqlServer.Search;
using Nachos.DataLayer.SqlServer.Storage;
using Nachos.DataLayer.SqlServer.Stores;
using Nachos.Hosting;

namespace Microsoft.Extensions.DependencyInjection;

public static class SqlServerBuilderExtensions
{
    /// <summary>
    /// Selects the SQL Server provider: <see cref="IMemoryStore"/> is a scoped <see cref="SqlMemoryStore"/>,
    /// <see cref="ISchemaManager"/> the dacpac <see cref="SchemaDeployer"/>, and one <see cref="SchemaGate"/> per
    /// container verifies (and, when <see cref="SqlServerOptions.AutomaticSchemaDeploymentEnabled"/>, deploys) the schema
    /// before the first store operation. A hosted <c>FullTextIndexMaintenance</c> creates the full-text index of message
    /// search where the server supports it, and reports its readiness through the singleton <see cref="FullTextIndexState"/>.
    /// </summary>
    /// <remarks>
    /// The last provider selected wins: any earlier <see cref="IMemoryStore"/> registration, and everything an earlier
    /// provider registered, is removed. Calling this again
    /// registers nothing twice; its <paramref name="configure"/> is applied to the same <see cref="SqlServerOptions"/>
    /// instance, after the earlier calls'. The options are read when the container is built, so configure them during
    /// registration only.
    /// </remarks>
    public static NachosBuilder UseSqlServer(this NachosBuilder builder, Action<SqlServerOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        // The application's callback runs outside the selection: what it registers is not the provider's, and if it
        // throws, the earlier provider is still in place.
        var options = builder.Services
            .Where(descriptor => descriptor.ServiceType == typeof(SqlServerOptions))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<SqlServerOptions>()
            .FirstOrDefault() ?? new SqlServerOptions();
        configure(options);

        // Shared with the application, so outside the selection: a later provider must not remove them.
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddLogging();
        return builder.SelectStorageProvider("SqlServer", services =>
        {
            // Only this instance counts: a factory or keyed registration of the application must not hide it.
            if (!services.Any(descriptor => descriptor.ServiceType == typeof(SqlServerOptions)
                && !descriptor.IsKeyedService
                && ReferenceEquals(descriptor.ImplementationInstance, options)))
            {
                services.AddSingleton(options);
            }

            services.RemoveAll<ISchemaManager>();
            services.AddSingleton<ISchemaManager, SchemaDeployer>();
            services.RemoveAll<SchemaGate>();
            services.AddSingleton(provider => new SchemaGate(
                provider.GetRequiredService<ISchemaManager>(), provider.GetRequiredService<SqlServerOptions>()));
            services.TryAddSingleton<FullTextIndexState>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, FullTextIndexMaintenance>(provider =>
            {
                var options = provider.GetRequiredService<SqlServerOptions>();
                var gate = provider.GetRequiredService<SchemaGate>();
                var clock = provider.GetRequiredService<TimeProvider>();
                var logger = provider.GetRequiredService<ILogger<FullTextIndexMaintenance>>();
                return new FullTextIndexMaintenance(
                    options,
                    gate,
                    provider.GetRequiredService<FullTextIndexState>(),
                    new SqlWorkQueue(new SqlStoreRuntime(options, gate, clock, logger)),
                    clock,
                    logger);
            }));
            services.RemoveAll<IMemoryStore>();
            services.AddScoped<IMemoryStore>(provider => new SqlMemoryStore(
                provider.GetRequiredService<SqlServerOptions>(),
                provider.GetRequiredService<SchemaGate>(),
                provider.GetRequiredService<FullTextIndexState>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<SqlMemoryStore>>()));
        });
    }

    /// <summary>
    /// Selects the SQL Server provider with the connection chosen by <see cref="SqlServerConnectionSelection"/>: the
    /// whole <see cref="SqlServerOptions.SectionName"/> section binds (so settings such as
    /// <see cref="SqlServerOptions.AutomaticSchemaDeploymentEnabled"/> keep working), then the selected connection string
    /// overrides whatever the section itself held.
    /// </summary>
    /// <exception cref="InvalidOperationException">No usable connection is configured (see <see cref="SqlServerConnectionSelection.Select"/>).</exception>
    public static NachosBuilder UseSqlServer(this NachosBuilder builder, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configuration);
        var connectionString = SqlServerConnectionSelection.Select(configuration);
        return builder.UseSqlServer(options =>
        {
            configuration.GetSection(SqlServerOptions.SectionName).Bind(options);
            options.ConnectionString = connectionString;
        });
    }
}
