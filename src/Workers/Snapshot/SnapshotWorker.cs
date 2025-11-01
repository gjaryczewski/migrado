using System.Threading;
using System.Threading.Channels;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Migrado.Workers.Snapshot;

public class SnapshotWorker : BackgroundService
{
    private readonly string _connectionString;
    private readonly int _delayInSec;
    private readonly string _startAt;
    private readonly string _snapshotName;
    private readonly string _snapshotSource;
    private readonly string _snapshotFile;

    private readonly ChannelWriter<string> _snapshotReadyChannel;
    private readonly ChannelReader<bool> _exportCompletedChannel;

    private readonly IHostApplicationLifetime _appLifetime;

    private readonly ILogger<SnapshotWorker> _logger;

    public SnapshotWorker(
        IConfiguration configuration,
        SnapshotChannels channels,
        IHostApplicationLifetime appLifetime,
        ILogger<SnapshotWorker> logger)
    {
        _connectionString = configuration.GetConnectionString("Snapshot") 
            ?? throw new InvalidOperationException("The 'Snapshot' connection string is not configured.");
        _startAt = configuration.GetValue<string>("Snapshot:StartAt")
            ?? string.Empty;
        _delayInSec = configuration.GetValue<int>("Snapshot:DelayInSec");
        _snapshotName = configuration.GetValue<string>("Snapshot:SnapshotName")
            ?? throw new InvalidOperationException("Snapshot:SnapshotName is not configured.");
        _snapshotSource = configuration.GetValue<string>("Snapshot:SourceName")
            ?? throw new InvalidOperationException("Snapshot:SourceName is not configured.");
        _snapshotFile = configuration.GetValue<string>("Snapshot:FileName")
            ?? throw new InvalidOperationException("Snapshot:FileName is not configured.");

        _snapshotReadyChannel = channels.SnapshotReady.Writer;
        _exportCompletedChannel = channels.ExportCompleted.Reader;

        _appLifetime = appLifetime;

        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SnapshotWorker started");

        try
        {
            await DelayStartupIfNeededAsync(stoppingToken);

            await CreateSnapshotAsync(stoppingToken);

            await NotifySnapshotReadyAsync(stoppingToken);

            await WaitForFilesExportedAsync(stoppingToken);

            await DropSnapshotAsync(stoppingToken);

        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("SnapshotWorker is stopping gracefully");
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("A configuration issue found: {details}", ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while creating snapshot");
        }

        _logger.LogInformation("Stopping SnapshotWorker");
        await base.StopAsync(stoppingToken);
        _logger.LogInformation("SnapshotWorker stopped");

        _appLifetime.StopApplication();
    }

    private async Task DelayStartupIfNeededAsync(CancellationToken stoppingToken)
    {
        await DelayStartupToScheduledTimeAsync(stoppingToken);

        await DelayStartupForTimePeriodAsync(stoppingToken);
    }

    private async Task DelayStartupToScheduledTimeAsync(CancellationToken stoppingToken)
    {
        if (_startAt == string.Empty)
        {
            return;
        }

        if (!TimeSpan.TryParse(_startAt, out var targetTime))
        {
            throw new ArgumentException("StartAt must be in HH:mm format", nameof(_startAt));
        }

        var now = DateTimeOffset.UtcNow;
        var scheduledTime = new DateTimeOffset(now.Year, now.Month, now.Day, targetTime.Hours, targetTime.Minutes, 0, TimeSpan.Zero);

        var delay = scheduledTime - now;
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentException($"The specified StartAt time '{_startAt}' has already passed for today.");
        }

        _logger.LogInformation("Waiting until scheduled snapshot time at {scheduledTime:yyyy-MM-dd HH:mm:ss} UTC", scheduledTime);

        await Task.Delay(delay, stoppingToken);
    }

    private async Task DelayStartupForTimePeriodAsync(CancellationToken stoppingToken)
    {
        if (_delayInSec <= 0)
        {
            return;
        }

        _logger.LogInformation("Delaying startup for {DelayInSec} seconds", _delayInSec);

        await Task.Delay(TimeSpan.FromSeconds(_delayInSec), stoppingToken);
    }

    private async Task CreateSnapshotAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Creating database snapshot");

        var sql = $"""
        CREATE DATABASE [{_snapshotName}] ON (
            NAME = [{_snapshotSource}],
            FILENAME = '{_snapshotFile}'
        ) AS SNAPSHOT OF [{_snapshotSource}];
        """;

        try
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(stoppingToken);
            await connection.ExecuteAsync(sql);

            _logger.LogInformation("Database snapshot created successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create database snapshot");
            throw;
        }
    }

    private async Task NotifySnapshotReadyAsync(CancellationToken stoppingToken)
    {
        await _snapshotReadyChannel.WriteAsync(_snapshotName, stoppingToken);
        _logger.LogInformation("SnapshotReady message written to channel");

        _snapshotReadyChannel.Complete();
    }

    private async Task WaitForFilesExportedAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Waiting for ExportCompleted message");

        await _exportCompletedChannel.ReadAsync(stoppingToken);

        _logger.LogInformation("ExportCompleted message received");
    }

    private async Task DropSnapshotAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Dropping database snapshot");

        var sql = $"""
        DROP DATABASE [{_snapshotName}];
        """;

        try
        {
            using var connection = new SqlConnection(_connectionString);
            await connection.OpenAsync(stoppingToken);
            await connection.ExecuteAsync(sql);
            _logger.LogInformation("Database snapshot dropped successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to drop database snapshot");
            throw;
        }
    }
}
