namespace Migrado.Workers.Schedule;

public static class DependencyInjection
{
    public static IServiceCollection AddScheduleWorker(this IServiceCollection services)
    {
        services.AddSingleton<ScheduleChannels>();
        services.AddHostedService<ScheduleWorker>();
        return services;
    }
}
