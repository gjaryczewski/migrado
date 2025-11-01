namespace Migrado.Workers.Snapshot;

public static class DependencyInjection
{
    public static IServiceCollection AddSnapshotWorker(this IServiceCollection services)
    {
        services.AddSingleton<SnapshotChannels>();
        services.AddHostedService<SnapshotWorker>();
        return services;
    }
}
