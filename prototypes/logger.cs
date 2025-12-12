/*
1. Project Setup

Ensure your project references the necessary packages:
XML

<ItemGroup>
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" Version="8.0.0" />
    <PackageReference Include="Microsoft.Data.Sqlite" Version="8.0.0" />
    </ItemGroup>
*/

/*
2. Configuration Options

Define the options for the provider, allowing configuration via appsettings.json.
*/

// File: SQLiteLoggerOptions.cs
public class SQLiteLoggerOptions
{
    public const string SQLiteLogger = "SQLiteLogger";
    
    public string ConnectionString { get; set; } = "Data Source=applogs.db;";
    
    // Performance optimization: Batch size for database inserts
    public int BatchSize { get; set; } = 500; 
    
    // Performance optimization: Maximum time to wait before flushing the batch
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(5);
    
    // Thread safety: Log level to filter messages
    public LogLevel LogLevel { get; set; } = LogLevel.Information;
}

/*
3. The Logger Implementation

This class holds the logic for queuing messages and is used by the .NET logging framework.
*/

// File: SQLiteLogger.cs
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

public class SQLiteLogger : ILogger
{
    private readonly string _name;
    private readonly SQLiteLoggerProvider _provider;
    
    public SQLiteLogger(string name, SQLiteLoggerProvider provider)
    {
        _name = name;
        _provider = provider;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull => default!;

    public bool IsEnabled(LogLevel logLevel)
    {
        // Use the provider's options to filter the log level
        return logLevel >= _provider.Options.LogLevel;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        // 1. Format the log message
        var message = formatter(state, exception);
        
        // 2. Create the log entry object
        var logEntry = new LogEntry
        {
            Timestamp = DateTimeOffset.Now,
            LogLevel = logLevel.ToString(),
            Category = _name,
            Message = message,
            Exception = exception?.ToString()
        };

        // 3. Thread-safe operation: Queue the log entry for the background writer
        _provider.WriteQueue.Enqueue(logEntry);
    }
}

// Data transfer object for the log entry
public class LogEntry
{
    public DateTimeOffset Timestamp { get; set; }
    public string LogLevel { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? Exception { get; set; }
}

/*
4. The Provider (Thread-Safe Batching and I/O)

This is the core of the thread-safe, high-performance optimization. It manages a single background task responsible for all I/O, eliminating database contention.
*/

// File: SQLiteLoggerProvider.cs
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;

[ProviderAlias("SQLite")]
public class SQLiteLoggerProvider : ILoggerProvider, IAsyncDisposable
{
    // Thread-Safe Queue: This is the producer/consumer queue (log message producer, provider is consumer)
    public readonly ConcurrentQueue<LogEntry> WriteQueue = new();
    
    private readonly Task _processorTask;
    private readonly CancellationTokenSource _cancellationTokenSource = new();

    public SQLiteLoggerOptions Options { get; }

    public SQLiteLoggerProvider(IOptions<SQLiteLoggerOptions> options)
    {
        Options = options.Value;
        
        // Initialize DB table and start the background writing task
        InitializeDatabase();
        _processorTask = Task.Run(ProcessLogQueueAsync);
    }

    // --- Database Initialization and Maintenance ---

    private void InitializeDatabase()
    {
        using var connection = new SqliteConnection(Options.ConnectionString);
        connection.Open();
        
        // Create the log table if it doesn't exist
        using var command = connection.CreateCommand();
        command.CommandText = 
        @"
        CREATE TABLE IF NOT EXISTS Logs (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Timestamp TEXT NOT NULL,
            LogLevel TEXT NOT NULL,
            Category TEXT NOT NULL,
            Message TEXT NOT NULL,
            Exception TEXT
        );
        ";
        command.ExecuteNonQuery();
    }

    // --- Performance Optimization: The Async Background Processor ---
    
    private async Task ProcessLogQueueAsync()
    {
        var token = _cancellationTokenSource.Token;
        
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Wait for the next flush interval or until the queue size is reached
                await Task.Delay(Options.FlushInterval, token);

                // Check if we have logs to process
                if (WriteQueue.IsEmpty) continue;

                // Drain the queue into a temporary list for batch processing
                var entriesToProcess = new List<LogEntry>();
                while (entriesToProcess.Count < Options.BatchSize && WriteQueue.TryDequeue(out var entry))
                {
                    entriesToProcess.Add(entry);
                }

                if (entriesToProcess.Any())
                {
                    await WriteBatchToDatabaseAsync(entriesToProcess, token);
                }
            }
            catch (TaskCanceledException)
            {
                // Expected on shutdown
            }
            catch (Exception ex)
            {
                // Handle or log error: cannot log using this provider to avoid recursion
                Console.WriteLine($"Error processing log queue: {ex.Message}");
            }
        }
        
        // On shutdown, process any remaining logs in the queue
        await WriteBatchToDatabaseAsync(WriteQueue.ToList(), CancellationToken.None);
    }

    // --- The actual I/O optimized for batching ---
    
    private async Task WriteBatchToDatabaseAsync(IEnumerable<LogEntry> entries, CancellationToken token)
    {
        using var connection = new SqliteConnection(Options.ConnectionString);
        await connection.OpenAsync(token);

        // Crucial for performance: wrap all inserts in a single transaction
        using var transaction = connection.BeginTransaction();
        
        using var command = connection.CreateCommand();
        
        // Use parameterized query to prevent SQL injection and improve performance
        command.CommandText = 
            "INSERT INTO Logs (Timestamp, LogLevel, Category, Message, Exception) " +
            "VALUES (@Timestamp, @LogLevel, @Category, @Message, @Exception)";

        var pTimestamp = command.Parameters.Add("@Timestamp", SqliteType.Text);
        var pLogLevel = command.Parameters.Add("@LogLevel", SqliteType.Text);
        var pCategory = command.Parameters.Add("@Category", SqliteType.Text);
        var pMessage = command.Parameters.Add("@Message", SqliteType.Text);
        var pException = command.Parameters.Add("@Exception", SqliteType.Text);

        foreach (var entry in entries)
        {
            pTimestamp.Value = entry.Timestamp.ToString("O"); // ISO 8601 for sorting
            pLogLevel.Value = entry.LogLevel;
            pCategory.Value = entry.Category;
            pMessage.Value = entry.Message;
            pException.Value = entry.Exception ?? (object)DBNull.Value;

            await command.ExecuteNonQueryAsync(token);
        }

        // Commit all inserts at once
        await transaction.CommitAsync(token);
    }
    
    // --- ILoggerProvider Implementation ---

    public ILogger CreateLogger(string categoryName)
    {
        return new SQLiteLogger(categoryName, this);
    }

    // --- Shutdown and Cleanup ---

    public void Dispose()
    {
        DisposeAsync().AsTask().Wait();
    }
    
    public async ValueTask DisposeAsync()
    {
        // Signal the background task to stop
        _cancellationTokenSource.Cancel();
        
        // Wait for the task to complete, ensuring all existing logs are flushed
        await _processorTask;
        
        _cancellationTokenSource.Dispose();
    }
}

/*
5. Extension Method (For Easy Configuration)

This allows users to add the provider easily in Program.cs.
*/

// File: SQLiteLoggerExtensions.cs
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Configuration;

public static class SQLiteLoggerExtensions
{
    public static ILoggingBuilder AddSQLiteLogger(
        this ILoggingBuilder builder)
    {
        builder.AddConfiguration();
        builder.Services.AddSingleton<ILoggerProvider, SQLiteLoggerProvider>();
        // The logger provider configuration will be read from the "SQLiteLogger" section
        LoggerProviderOptions.RegisterProviderOptions<SQLiteLoggerOptions, SQLiteLoggerProvider>(builder.Services);
        return builder;
    }
    
    // Overload for in-code configuration
    public static ILoggingBuilder AddSQLiteLogger(
        this ILoggingBuilder builder,
        Action<SQLiteLoggerOptions> configure)
    {
        builder.AddSQLiteLogger();
        builder.Services.Configure(configure);
        return builder;
    }
}