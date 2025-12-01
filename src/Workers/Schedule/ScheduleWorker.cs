using System.Threading.Channels;
using Dapper;
using Microsoft.Data.SqlClient;
using Migrado.Workers.Snapshot;

namespace Migrado.Workers.Schedule;

public class ScheduleWorker : BackgroundService
{
    private readonly string _connectionString;

    private readonly List<Model> _models;

    private readonly ChannelReader<string> _snapshotReadyChannel;
    private readonly ChannelWriter<bool> _scheduleReadyChannel;

    private readonly ILogger<ScheduleWorker> _logger;

    public ScheduleWorker(
        IConfiguration configuration,
        SnapshotChannels snapshotChannels,
        ScheduleChannels scheduleChannels,
        ILogger<ScheduleWorker> logger)
    {
        _connectionString = configuration.GetConnectionString("Export")
            ?? throw new InvalidOperationException("The 'Export' connection string is not configured.");

        _models = configuration.GetSection("Models")
            .Get<List<Model>>() 
            ?? throw new InvalidOperationException("No models configured in 'Models' section.");

        _snapshotReadyChannel = snapshotChannels.SnapshotReady.Reader;
        _scheduleReadyChannel = scheduleChannels.ScheduleReady.Writer;

        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ScheduleWorker started");

        try
        {
            await PlanBatchesAsync(stoppingToken);

            await NotifyScheduleReadyAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("ScheduleWorker is stopping gracefully");
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("A configuration issue found: {details}", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while creating schedule");
        }

        _logger.LogInformation("Stopping ScheduleWorker");
        await base.StopAsync(stoppingToken);
        _logger.LogInformation("ScheduleWorker stopped");
    }

    private async Task PlanBatchesAsync(CancellationToken stoppingToken)
    {
        throw new NotImplementedException();
    }

    private async Task NotifyScheduleReadyAsync(CancellationToken stoppingToken)
    {
        await _scheduleReadyChannel.WriteAsync(true, stoppingToken);
        _logger.LogInformation("SnapshotReady message written to channel");

        _scheduleReadyChannel.Complete();
    }
}
