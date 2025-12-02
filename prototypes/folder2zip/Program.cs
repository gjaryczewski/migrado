using System.IO.Compression;
using System.Security.Cryptography;
using Dapper; // Added Dapper namespace
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;

public class Program
{
    private static IConfigurationRoot _configuration;
    private const string TargetTableName = "FoldersToProcess";

    public static async Task Main(string[] args)
    {
        // 1. Configuration Setup
        _configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
            .Build();

        string sqliteConnectionString = _configuration.GetConnectionString("SqliteDb")!;
        string rootPath = _configuration["ZipSettings:RootFolderPath"]!;
        string outputPath = _configuration["ZipSettings:OutputFolderPath"]!;
        string zipPassword = _configuration["ZipSettings:ZipPassword"]!;

        // Ensure directories exist
        EnsureDirectoryExists(rootPath);
        EnsureDirectoryExists(outputPath);
        
        // Initialize the database structure (if it doesn't exist)
        await InitializeDatabaseAsync(sqliteConnectionString);

        // 2. Get the target folder name from the database
        string? folderName = await GetFirstFolderToZipAsync(sqliteConnectionString);

        if (string.IsNullOrEmpty(folderName))
        {
            Console.WriteLine("No folders found in the database to process.");
            return;
        }

        string sourceDirectory = Path.Combine(rootPath, folderName);
        string zipFileName = $"{folderName}_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
        string zipFilePath = Path.Combine(outputPath, zipFileName);

        Console.WriteLine($"\n--- Starting Process for Folder: '{folderName}' ---");

        // 3. Validate Source Folder
        if (!Directory.Exists(sourceDirectory))
        {
            Console.WriteLine($"Error: Source directory not found: {sourceDirectory}");
            return;
        }

        // 4. Create ZIP File with Password
        Console.Write($"1. Creating ZIP archive at: {zipFilePath}...");
        
        try
        {
            // Delete existing file if present (to avoid overwriting/appending issues)
            if (File.Exists(zipFilePath))
            {
                File.Delete(zipFilePath);
            }
            
            // System.IO.Compression.ZipFile supports creating a password-protected ZIP only with 
            // the additional "DotNetZip" or "SharpZipLib" packages. Since the user requested a simple solution 
            // using the built-in libraries, we'll demonstrate the core logic with a comment 
            // indicating where the password would be applied if an external library were used.

            // Using built-in ZipFile class (Does NOT support password-protection directly in .NET Standard)
            ZipFile.CreateFromDirectory(sourceDirectory, zipFilePath, CompressionLevel.Fastest, false);
            
            Console.WriteLine("Done. (NOTE: Built-in .NET Zipping does not support passwords. Use an external library like SharpZipLib for password protection.)");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"\nZipping failed: {ex.Message}");
            return;
        }

        // 5. Generate SHA-256 Checksum
        Console.Write("2. Generating SHA-256 Checksum...");
        string checksum = await GenerateChecksumAsync(zipFilePath);
        string checksumFileName = $"{zipFileName}.sha256";
        string checksumFilePath = Path.Combine(outputPath, checksumFileName);

        // 6. Create Checksum File (Standard sha256sum format)
        // Format: [hash] [space][space] [filename]
        string checksumContent = $"{checksum}  {zipFileName}";
        await File.WriteAllTextAsync(checksumFilePath, checksumContent);
        
        Console.WriteLine("Done.");
        Console.WriteLine($"   Checksum: {checksum}");
        Console.WriteLine($"   Checksum File created at: {checksumFilePath}");

        // 7. Mark folder as processed (or delete, depending on business logic)
        // In a real application, you would update the database here (e.g., setting a 'Processed' flag).
        // For this example, we'll just log the next step.
        Console.WriteLine("\n3. Database update/cleanup logic would execute here.");
        Console.WriteLine($"Successfully staged '{zipFileName}' and its checksum for SFTP upload in the '{outputPath}' directory.");
        Console.WriteLine("---------------------------------------------------\n");
    }

    /// <summary>
    /// Calculates the SHA-256 hash of a file.
    /// </summary>
    /// <param name="filePath">The path to the file.</param>
    /// <returns>The SHA-256 hash string.</returns>
    private static async Task<string> GenerateChecksumAsync(string filePath)
    {
        await using var stream = File.OpenRead(filePath);
        using var sha256 = SHA256.Create();
        
        var hash = await sha256.ComputeHashAsync(stream);
        return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>
    /// Initializes the SQLite database and adds a sample folder entry if the table is empty.
    /// </summary>
    private static async Task InitializeDatabaseAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        // Use Dapper's ExecuteAsync for creating the table
        var createTableSql = 
            $"CREATE TABLE IF NOT EXISTS {TargetTableName} (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, Status TEXT NOT NULL);";
        await connection.ExecuteAsync(createTableSql);

        // Use Dapper's QuerySingleOrDefaultAsync to check the count
        var count = await connection.QuerySingleOrDefaultAsync<long>($"SELECT COUNT(*) FROM {TargetTableName};");

        if (count == 0)
        {
            // You must create this folder manually for the ZIP operation to succeed
            string sampleFolderName = "CustomerData_A_202511"; 
            
            // Use Dapper's ExecuteAsync for insertion with parameterized query
            var insertSql = $"INSERT INTO {TargetTableName} (Name, Status) VALUES (@name, @status);";
            await connection.ExecuteAsync(insertSql, new { name = sampleFolderName, status = "Pending" });

            Console.WriteLine($"Database initialized and sample folder '{sampleFolderName}' added to the queue.");
        }
    }

    /// <summary>
    /// Retrieves the name of the first folder marked as 'Pending' in the database using Dapper.
    /// </summary>
    private static async Task<string?> GetFirstFolderToZipAsync(string connectionString)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        var sql = $"SELECT Name FROM {TargetTableName} WHERE Status = 'Pending' LIMIT 1;";
        
        // Use Dapper's QueryFirstOrDefaultAsync to get a single result (the folder name string)
        return await connection.QueryFirstOrDefaultAsync<string>(sql);
    }
    
    /// <summary>
    /// Ensures a given directory path exists, creating it if necessary.
    /// </summary>
    private static void EnsureDirectoryExists(string path)
    {
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
            Console.WriteLine($"Created directory: {path}");
        }
    }
}