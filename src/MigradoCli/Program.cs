using System.ComponentModel;
using System.Data;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
    
using Dapper;

using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using Renci.SshNet;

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

record DatabaseExportSettings
{
    public string Name { get; init; } = string.Empty;
    public string ConnectionString { get; init; } = string.Empty;
    public string[] PreScripts { get; init; } = [];
    public string[] Tables { get; init; } = [];
    public string[] PostScripts { get; init; } = [];
    public string[] Reports { get; init; } = [];
}

record OutputSettings
{
    public required string RootPath { get; init; }
}

record SftpSettings
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public required string Username { get; init; }
    public required string Password { get; init; }
    public required string RemotePath { get; init; }
}

record UploadSettings
{
    public required string RootPath { get; init; }
    public required SftpSettings Sftp { get; init; }
}

record ExportSettings
{
    public required DatabaseExportSettings[] Databases { get; init; }
    public required OutputSettings Output { get; init; }
    public required UploadSettings Upload { get; init; }
}

record LoggingSettings
{
    public required string DatabasePath { get; init; }
    public required string MinimumLevel { get; init; }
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
            ?? throw new ArgumentException("Logging settings are not configured properly.");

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
        Console.WriteLine($"Export command started.");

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
    private readonly JsonSerializerOptions _jsonOptions;
    private string _zipFilePath = string.Empty;
    private string _checksumFilePath = string.Empty;

    public ExportWorkflow(ILogger<ExportWorkflow> logger, ExportSettings settings)
    {
        _logger = logger;
        _settings = settings;
        _jsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    public int Run()
    {
        if (_settings?.Databases is null || _settings.Databases.Length == 0)
        {
            throw new ArgumentException("No databases configured for export.");
        }

        _logger.LogInformation("Export workflow started.");

        PrepareOutputDirectory();

        foreach (var database in _settings.Databases)
        {
            _logger.LogInformation("Processing database: {DatabaseName}", database.Name);

            try
            {
                using var connection = ConnectToDatabase(database);

                RunPreScripts(connection, database);
                DumpTables(connection, database);
                RunPostScripts(connection, database);
                RunReports(connection, database);

                _logger.LogInformation("Successfully processed database: {DatabaseName}", database.Name);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process database: {DatabaseName}", database.Name);
                return -1;
            }
        }

        CompressOutputFiles();
        CalculateChecksum();
        TransferToSftpShare();

        _logger.LogInformation("Export workflow finished.");
        return 0;
    }

    private void PrepareOutputDirectory()
    {
        Directory.CreateDirectory(_settings.Output.RootPath);
        _logger.LogInformation("Output directory: {OutputPath}", Path.GetFullPath(_settings.Output.RootPath));
    }

    private IDbConnection ConnectToDatabase(DatabaseExportSettings database)
    {
        _logger.LogInformation("Connecting to database: {DatabaseName}", database.Name);

        var connection = new SqlConnection(database.ConnectionString);
        connection.Open();

        _logger.LogInformation("Successfully connected to database: {DatabaseName}", database.Name);
        return connection;
    }

    private void RunPreScripts(IDbConnection connection, DatabaseExportSettings database)
    {
        if (database.PreScripts is null || database.PreScripts.Length == 0)
        {
            _logger.LogInformation("No pre-scripts configured for database: {DatabaseName}", database.Name);
            return;
        }

        _logger.LogInformation("Running {Count} pre-script(s) for database: {DatabaseName}", database.PreScripts.Length, database.Name);

        var scriptsDirectory = Path.Combine("export", database.Name, "prescripts");

        foreach (var scriptPath in database.PreScripts)
        {
            var fullPath = Path.Combine(scriptsDirectory, scriptPath);
            ExecuteScriptFile(connection, fullPath, "pre-script");
        }

        _logger.LogInformation("Completed pre-scripts for database: {DatabaseName}", database.Name);
    }

    private void DumpTables(IDbConnection connection, DatabaseExportSettings database)
    {
        if (database.Tables is null || database.Tables.Length == 0)
        {
            _logger.LogInformation("No tables configured for export from database: {DatabaseName}", database.Name);
            return;
        }

        _logger.LogInformation("Dumping {Count} table(s) from database: {DatabaseName}", database.Tables.Length, database.Name);

        foreach (var table in database.Tables)
        {
            DumpTable(connection, database.Name, table);
        }

        _logger.LogInformation("Completed table dumps for database: {DatabaseName}", database.Name);
    }

    private void DumpTable(IDbConnection connection, string databaseName, string tableName)
    {
        _logger.LogInformation("Dumping table: {TableName} from database: {DatabaseName}", tableName, databaseName);

        var fileName = $"{databaseName}_{tableName}.json";
        var outputPath = Path.Combine(_settings.Output.RootPath, fileName);

        var data = connection.Query($"SELECT * FROM {tableName}");
        
        var jsonData = new
        {
            Database = databaseName,
            Table = tableName,
            ExportedAt = DateTime.UtcNow,
            RowCount = data.Count(),
            Data = data
        };

        var json = JsonSerializer.Serialize(jsonData, _jsonOptions);
        File.WriteAllText(outputPath, json);

        _logger.LogInformation("Exported {RowCount} row(s) from table {TableName} to {OutputPath}", 
            jsonData.RowCount, tableName, outputPath);
    }

    private void RunPostScripts(IDbConnection connection, DatabaseExportSettings database)
    {
        if (database.PostScripts is null || database.PostScripts.Length == 0)
        {
            _logger.LogInformation("No post-scripts configured for database: {DatabaseName}", database.Name);
            return;
        }

        _logger.LogInformation("Running {Count} post-script(s) for database: {DatabaseName}", database.PostScripts.Length, database.Name);

        var scriptsDirectory = Path.Combine("export", database.Name, "postscripts");

        foreach (var scriptPath in database.PostScripts)
        {
            var fullPath = Path.Combine(scriptsDirectory, scriptPath);
            ExecuteScriptFile(connection, fullPath, "post-script");
        }

        _logger.LogInformation("Completed post-scripts for database: {DatabaseName}", database.Name);
    }

    private void RunReports(IDbConnection connection, DatabaseExportSettings database)
    {
        if (database.Reports is null || database.Reports.Length == 0)
        {
            _logger.LogInformation("No reports configured for database: {DatabaseName}", database.Name);
            return;
        }

        _logger.LogInformation("Running {Count} report(s) for database: {DatabaseName}", database.Reports.Length, database.Name);

        foreach (var reportPath in database.Reports)
        {
            var fullPath = Path.Combine("export", database.Name, "reports", reportPath);
            ExecuteReportScript(connection, database.Name, fullPath);
        }

        _logger.LogInformation("Completed reports for database: {DatabaseName}", database.Name);
    }

    private void ExecuteScriptFile(IDbConnection connection, string scriptPath, string scriptType)
    {
        _logger.LogInformation("Executing {ScriptType}: {ScriptPath}", scriptType, scriptPath);

        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"Script file not found: {scriptPath}");
        }

        var script = File.ReadAllText(scriptPath);
        connection.Execute(script);

        _logger.LogInformation("Successfully executed {ScriptType}: {ScriptPath}", scriptType, scriptPath);
    }

    private void ExecuteReportScript(IDbConnection connection, string databaseName, string scriptPath)
    {
        _logger.LogInformation("Executing report script: {ScriptPath} for database: {DatabaseName}", scriptPath, databaseName);

        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"Report script file not found: {scriptPath}");
        }

        var script = File.ReadAllText(scriptPath);
        var results = connection.Query(script);

        var reportName = Path.GetFileNameWithoutExtension(scriptPath);
        var fileName = $"{databaseName}_report_{reportName}.json";
        var outputPath = Path.Combine(_settings.Output.RootPath, fileName);

        var jsonData = new
        {
            Database = databaseName,
            Report = reportName,
            ScriptPath = scriptPath,
            ExecutedAt = DateTime.UtcNow,
            RowCount = results.Count(),
            Data = results
        };

        var json = JsonSerializer.Serialize(jsonData, _jsonOptions);
        File.WriteAllText(outputPath, json);

        _logger.LogInformation("Report {ReportName} results ({RowCount} row(s)) written to: {OutputPath}", 
            reportName, jsonData.RowCount, outputPath);
    }

    private void CompressOutputFiles()
    {
        _logger.LogInformation("Compressing output files...");

        var jsonFiles = Directory.GetFiles(_settings.Output.RootPath, "*.json");

        if (jsonFiles.Length == 0)
        {
            _logger.LogWarning("No JSON files found to compress in: {OutputPath}", _settings.Output.RootPath);
            return;
        }

        Directory.CreateDirectory(_settings.Upload.RootPath);

        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var zipFileName = $"export_{timestamp}.zip";
        _zipFilePath = Path.Combine(_settings.Upload.RootPath, zipFileName);

        using (var zipArchive = ZipFile.Open(_zipFilePath, ZipArchiveMode.Create))
        {
            foreach (var jsonFile in jsonFiles)
            {
                var entryName = Path.GetFileName(jsonFile);
                zipArchive.CreateEntryFromFile(jsonFile, entryName, CompressionLevel.Optimal);
                _logger.LogInformation("Added {FileName} to archive", entryName);
            }
        }

        _logger.LogInformation("Compressed {FileCount} file(s) to: {ZipPath}", jsonFiles.Length, _zipFilePath);
    }

    private void CalculateChecksum()
    {
        if (string.IsNullOrEmpty(_zipFilePath) || !File.Exists(_zipFilePath))
        {
            _logger.LogWarning("No ZIP file found to calculate checksum");
            return;
        }

        _logger.LogInformation("Calculating checksum for: {ZipPath}", _zipFilePath);

        using var stream = File.OpenRead(_zipFilePath);
        var hashBytes = SHA256.HashData(stream);
        var checksum = BitConverter.ToString(hashBytes).Replace("-", string.Empty).ToLowerInvariant();

        _checksumFilePath = $"{_zipFilePath}.sha256";
        var checksumContent = $"{checksum} *{Path.GetFileName(_zipFilePath)}";
        File.WriteAllText(_checksumFilePath, checksumContent);

        _logger.LogInformation("Checksum calculated and saved to: {ChecksumPath}", _checksumFilePath);
        _logger.LogInformation("SHA256: {Checksum}", checksum);
    }

    private void TransferToSftpShare()
    {
        if (string.IsNullOrEmpty(_zipFilePath) || !File.Exists(_zipFilePath))
        {
            _logger.LogWarning("No ZIP file found to transfer");
            return;
        }

        if (string.IsNullOrEmpty(_checksumFilePath) || !File.Exists(_checksumFilePath))
        {
            _logger.LogWarning("No checksum file found to transfer");
            return;
        }

        _logger.LogInformation("Connecting to SFTP server: {Host}:{Port}", _settings.Upload.Sftp.Host, _settings.Upload.Sftp.Port);

        try
        {
            using var client = new SftpClient(_settings.Upload.Sftp.Host, _settings.Upload.Sftp.Port,
                _settings.Upload.Sftp.Username, _settings.Upload.Sftp.Password);

            client.Connect();
            _logger.LogInformation("Successfully connected to SFTP server");

            EnsureRemoteDirectoryExists(client, _settings.Upload.Sftp.RemotePath);
            UploadZipFile(client);
            UploadChecksumFile(client);

            client.Disconnect();
            _logger.LogInformation("SFTP transfer completed successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to transfer files to SFTP server");
            throw;
        }
    }

    private void EnsureRemoteDirectoryExists(SftpClient client, string remotePath)
    {
        if (!client.Exists(remotePath))
        {
            _logger.LogInformation("Creating remote directory: {RemotePath}", remotePath);
            client.CreateDirectory(remotePath);
            _logger.LogInformation("Remote directory created");
        }
    }

    private void UploadZipFile(SftpClient client)
    {
        var zipFileName = Path.GetFileName(_zipFilePath);
        var remoteZipPath = $"{_settings.Upload.Sftp.RemotePath}/{zipFileName}";

        using (var zipStream = File.OpenRead(_zipFilePath))
        {
            _logger.LogInformation("Uploading ZIP file: {FileName} ({FileSize} bytes)", zipFileName, zipStream.Length);
            client.UploadFile(zipStream, remoteZipPath, true);
            _logger.LogInformation("Successfully uploaded ZIP file to: {RemotePath}", remoteZipPath);
        }
    }

    private void UploadChecksumFile(SftpClient client)
    {
        var checksumFileName = Path.GetFileName(_checksumFilePath);
        var remoteChecksumPath = $"{_settings.Upload.Sftp.RemotePath}/{checksumFileName}";

        using (var checksumStream = File.OpenRead(_checksumFilePath))
        {
            _logger.LogInformation("Uploading checksum file: {FileName} ({FileSize} bytes)", checksumFileName, checksumStream.Length);
            client.UploadFile(checksumStream, remoteChecksumPath, true);
            _logger.LogInformation("Successfully uploaded checksum file to: {RemotePath}", remoteChecksumPath);
        }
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
        if (string.IsNullOrWhiteSpace(databasePath))
        {
            throw new FileNotFoundException("Path to the logging database is not set. Check appsettings.json, section Logging:SQLite:DatabasePath.");
        }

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
        {
            return;
        }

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
