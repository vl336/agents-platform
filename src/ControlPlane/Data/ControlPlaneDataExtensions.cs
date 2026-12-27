using ControlPlane.Data.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ControlPlane.Data;

public static class ControlPlaneDataExtensions
{
    public static IHostApplicationBuilder AddControlPlaneDatabase(
        this IHostApplicationBuilder builder,
        string connectionName = "agents-platform",
        bool disableRetry = false)
    {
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
}
