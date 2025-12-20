using System.ComponentModel;
using System.Threading.Channels;
    
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using Spectre.Console;
using Spectre.Console.Cli;

namespace MigradoCli;

internal class Program
{
    static int Main(string[] args)
    {
        var app = new CommandApp();

        app.Configure(config =>
        {
            config.AddCommand<ExportCommand>("export");

            config.PropagateExceptions();
        });

        try
        {
            return app.Run(args);
        }
        catch (Exception ex)
        {
            AnsiConsole.WriteException(ex, ExceptionFormats.NoStackTrace);
            return -99;
        }
    }
}

record ExportSettings
{
    public string[] Databases { get; init; } = [];
}

record LoggingSettings
{
    public string DatabasePath { get; init; } = "logs.db";
    public string MinimumLevel { get; init; } = "Information";
}

record LogEntry(DateTime Timestamp, string Level, string Category, string Message, string? Exception, string TraceId);

class AppConfiguration
{
    public static IConfiguration Load()
    {
        var settingsPath = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
        if (!File.Exists(settingsPath))
        {
            throw new ArgumentException($"The appsettings.json file not found, expected location: {settingsPath}");
        }

        return new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"), optional: true)
            .Build();
    }
}

class AppLogging
{
    public static ILoggerFactory CreateLoggerFactory(IConfiguration configuration, string traceId)
    {
        var loggingSettings = configuration.GetSection("Logging:SQLite").Get<LoggingSettings>()
            ?? new LoggingSettings();

        return LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(Enum.Parse<LogLevel>(loggingSettings.MinimumLevel));
            builder.AddProvider(new SqliteLoggerProvider(loggingSettings.DatabasePath, traceId));
        });
    }
}

class TraceableCommandSettings : CommandSettings
{
    [CommandOption("-t|--trace-id", isRequired: false)]
    [Description("Trace identifier for logging and tracking")]
    public string? TraceId { get; init; }
}

class ExportCommandSettings : TraceableCommandSettings
{
}

class ExportCommand : Command<ExportCommandSettings>
{
    public override int Execute(CommandContext context, ExportCommandSettings commandSettings, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Starting export command...");

        var traceId = commandSettings.TraceId ?? Guid.NewGuid().ToString();        
        Console.WriteLine($"Trace activity with the following command:\n\tmigrado logs --trace-id {traceId}");

        var configuration = AppConfiguration.Load();

        var settings = configuration.GetSection("Export").Get<ExportSettings>()
            ?? throw new ArgumentException("Export settings are not configured properly.");

        using var loggerFactory = AppLogging.CreateLoggerFactory(configuration, traceId);

        var result = new ExportWorkflow(loggerFactory.CreateLogger<ExportWorkflow>(), settings).Run();

        Console.WriteLine("Export command finished.");

        return result;
    }
}

class ExportWorkflow
{
    private readonly ILogger<ExportWorkflow> _logger;
    private readonly ExportSettings _settings;

    public ExportWorkflow(ILogger<ExportWorkflow> logger, ExportSettings settings)
    {
        _logger = logger;
        _settings = settings;
    }

    public int Run()
    {
        if (_settings?.Databases is null || _settings.Databases.Length == 0)
        {
            throw new ArgumentException("No databases configured for export.");
        }

        foreach (var database in _settings.Databases)
        {
            _logger.LogInformation("Processing database: {DatabaseName}", database);
        }

        return 0;
    }
}

class SqliteLoggerProvider : ILoggerProvider
{
    readonly string _databasePath;
    readonly string _traceId;
    readonly Channel<LogEntry> _channel;
    readonly Task _writerTask;

    public SqliteLoggerProvider(string databasePath, string traceId)
    {
        _databasePath = databasePath;
        _traceId = traceId;
        _channel = Channel.CreateUnbounded<LogEntry>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        InitializeDatabase();
        _writerTask = Task.Run(() => ProcessLogEntriesAsync());
    }

    void InitializeDatabase()
    {
        using var connection = new SqliteConnection($"Data Source={_databasePath}");
        connection.Open();

        connection.Execute("PRAGMA journal_mode=WAL;");
        
        connection.Execute(@"
            CREATE TABLE IF NOT EXISTS Logs (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Timestamp TEXT NOT NULL,
                Level TEXT NOT NULL,
                Category TEXT NOT NULL,
                Message TEXT NOT NULL,
                Exception TEXT,
                TraceId TEXT NOT NULL
            )");

        connection.Execute("CREATE INDEX IF NOT EXISTS IX_Logs_TraceId ON Logs(TraceId)");
    }

    async Task ProcessLogEntriesAsync()
    {
        using var connection = new SqliteConnection($"Data Source={_databasePath}");
        await connection.OpenAsync();

        await foreach (var entry in _channel.Reader.ReadAllAsync())
        {
            await connection.ExecuteAsync(@"
                INSERT INTO Logs (Timestamp, Level, Category, Message, Exception, TraceId)
                VALUES (@timestamp, @level, @category, @message, @exception, @traceId)",
                new
                {
                    timestamp = entry.Timestamp.ToString("o"),
                    level = entry.Level,
                    category = entry.Category,
                    message = entry.Message,
                    exception = entry.Exception ?? string.Empty,
                    traceId = entry.TraceId
                });
        }
    }

    public ILogger CreateLogger(string categoryName) => new SqliteLogger(categoryName, _channel.Writer, _traceId);

    public void Dispose()
    {
        _channel.Writer.Complete();
        _writerTask.Wait();
    }
}

class SqliteLogger : ILogger
{
    readonly string _categoryName;
    readonly ChannelWriter<LogEntry> _writer;
    readonly string _traceId;

    public SqliteLogger(string categoryName, ChannelWriter<LogEntry> writer, string traceId)
    {
        _categoryName = categoryName;
        _writer = writer;
        _traceId = traceId;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
            return;

        var message = formatter(state, exception);
        var entry = new LogEntry(DateTime.UtcNow, logLevel.ToString(), _categoryName, message, exception?.ToString(), _traceId);
        
        _writer.TryWrite(entry);

        if (logLevel == LogLevel.Critical || logLevel == LogLevel.Error)
        {
            Console.Error.WriteLine($"[{logLevel}] [{_traceId}] {_categoryName}: {message}");
            if (exception != null)
            {
                Console.Error.WriteLine(exception);
            }
        }
    }
}
