using ControlPlane.Data.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace ControlPlane.Data;

public static class ControlPlaneDataExtensions
{
    public static IHostApplicationBuilder AddControlPlaneDatabase(
        this IHostApplicationBuilder builder,
        string connectionName = "agents-platform",
        bool disableRetry = false)
    {
        EnsureConnectionStringFromPostgresEnv(builder.Configuration, connectionName);

        builder.AddNpgsqlDbContext<ControlPlaneDbContext>(
            connectionName,
            configureSettings: settings => settings.DisableRetry = disableRetry);

        builder.Services.AddDbContextFactory<ControlPlaneDbContext>();
        builder.Services.AddSingleton<IUnitOfWorkFactory<IControlPlaneUnitOfWork>, ControlPlaneUnitOfWorkFactory>();
        builder.Services.AddScoped<IControlPlaneUnitOfWork, ControlPlaneUnitOfWork>();
        builder.Services.AddSingleton<ControlPlaneDatabaseMigrator>();
        builder.Services.AddSingleton<ITaskQueueService, PostgresTaskQueueService>();

        return builder;
    }

    /// <summary>
    /// Safely constructs the Npgsql connection string using <see cref="NpgsqlConnectionStringBuilder"/>
    /// from discrete POSTGRES_* environment variables when ConnectionStrings:{name} is not explicitly set,
    /// avoiding unescaped secret interpolation in Kubernetes YAML.
    /// </summary>
    private static void EnsureConnectionStringFromPostgresEnv(IConfigurationManager configuration, string connectionName)
    {
        if (!string.IsNullOrWhiteSpace(configuration.GetConnectionString(connectionName)))
        {
            return;
        }

        var user = configuration["POSTGRES_USER"];
        var password = configuration["POSTGRES_PASSWORD"];
        var database = configuration["POSTGRES_DB"];

        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(database))
        {
            return;
        }

        var host = string.IsNullOrWhiteSpace(configuration["POSTGRES_HOST"])
            ? "postgres.platform-control.svc.cluster.local"
            : configuration["POSTGRES_HOST"]!.Trim();

        var port = int.TryParse(configuration["POSTGRES_PORT"], out var parsedPort) && parsedPort is >= 1 and <= 65535
            ? parsedPort
            : 5432;

        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = database,
            Username = user,
            Password = password
        };

        configuration[$"ConnectionStrings:{connectionName}"] = csb.ConnectionString;
    }
}
