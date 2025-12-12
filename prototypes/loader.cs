using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient; // Use Microsoft.Data.SqlClient for modern .NET
using System.IO;
using System.Text.Json;
using System.Linq;

// NOTE: Replace 'System.Data.SqlClient' with 'Microsoft.Data.SqlClient' 
// for modern .NET Core/5+ projects. Ensure the package is installed.

public class JsonToSqlBulkLoader
{
    // --- Configuration ---
    private const string ConnectionString = "Your_SQL_Server_Connection_String_Here";
    private const int BulkCopyBatchSize = 5000; // Optimal batch size for SQL Server
    
    // --- Main Execution Method ---
    public static void ProcessAllJsonFiles(string directoryPath)
    {
        Console.WriteLine($"Starting bulk load process from directory: {directoryPath}");

        // Example: Files like "Orders_001.json", "Orders_002.json", "Customers_001.json"
        var filePaths = Directory.EnumerateFiles(directoryPath, "*.json");

        foreach (var filePath in filePaths)
        {
            try
            {
                // 1. Determine the target table name from the file name (e.g., "Orders" from "Orders_001.json")
                string fileName = Path.GetFileNameWithoutExtension(filePath);
                string tableName = GetTableNameFromFile(fileName); 
                
                Console.WriteLine($"\nProcessing file: {fileName}. Target table: {tableName}");

                // 2. Perform the streaming read and bulk load
                StreamJsonAndBulkLoad(filePath, tableName);
                
                Console.WriteLine($"Successfully finished bulk load for file: {fileName}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ERROR processing file {filePath}: {ex.Message}");
                // Log the exception and continue to the next file or re-throw
            }
        }
        Console.WriteLine("\nAll file processing complete.");
    }
    
    // --- Helper to extract Table Name ---
    private static string GetTableNameFromFile(string fileName)
    {
        // Simple logic: Assume the table name is before the last underscore, e.g., "Orders_001" -> "Orders"
        int lastUnderscore = fileName.LastIndexOf('_');
        return lastUnderscore > 0 ? fileName.Substring(0, lastUnderscore) : fileName;
    }


    // --- Core Low-Memory Streaming and Bulk Load Logic ---
    private static void StreamJsonAndBulkLoad(string filePath, string tableName)
    {
        // DataTable will act as the in-memory buffer for SqlBulkCopy
        DataTable bufferTable = new DataTable(tableName);
        long recordsProcessed = 0;
        
        // Use a List to keep track of discovered columns/data types
        List<string> discoveredColumns = new List<string>();

        // 1. The Low-Memory Streaming Part: Read the file byte-by-byte
        using (var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read))
        {
            var reader = new Utf8JsonReader(fileStream);

            // Skip to the start of the array: '['
            while (reader.Read() && reader.TokenType != JsonTokenType.StartArray) { }
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("File does not start with a JSON array.");
            
            // Loop through array items until EndArray: ']'
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    // Use JsonElement.ParseValue to read the single, flat object into memory (e.g., 1KB)
                    using var itemElement = JsonElement.ParseValue(ref reader);
                    
                    // Convert the JsonElement into a DataRow
                    DataRow newRow = bufferTable.NewRow();
                    
                    // --- Dynamic Column Discovery & Mapping ---
                    foreach (var property in itemElement.EnumerateObject())
                    {
                        // First pass: dynamically add columns to the DataTable
                        if (!bufferTable.Columns.Contains(property.Name))
                        {
                            // A simple heuristic: assume string type for simplicity,
                            // or use a more complex type inference based on property.Value.ValueKind
                            bufferTable.Columns.Add(property.Name, typeof(string)); 
                        }
                        
                        // Set the value. Convert everything to string for the simple schema.
                        newRow[property.Name] = property.Value.ToString();
                    }
                    
                    // Add the populated row to the in-memory buffer
                    bufferTable.Rows.Add(newRow);
                    recordsProcessed++;

                    // 2. The Bulk Load Trigger: Check if the buffer is full
                    if (bufferTable.Rows.Count >= BulkCopyBatchSize)
                    {
                        LoadToSql(bufferTable, tableName);
                        bufferTable.Clear(); // Clear the buffer, free memory
                    }
                }
            }
        }

        // 3. Final Load: Load any remaining records in the buffer
        if (bufferTable.Rows.Count > 0)
        {
            LoadToSql(bufferTable, tableName);
        }
        
        Console.WriteLine($"Total records processed for {tableName}: {recordsProcessed}");
    }
    
    // --- High-Performance SQL Server Write ---
    private static void LoadToSql(DataTable data, string targetTable)
    {
        using (var connection = new SqlConnection(ConnectionString))
        {
            connection.Open();
            using (SqlBulkCopy bulkCopy = new SqlBulkCopy(connection))
            {
                bulkCopy.DestinationTableName = targetTable;
                bulkCopy.BatchSize = data.Rows.Count; // Use the current buffer size as the batch size

                // Map columns from the DataTable to the SQL Server table
                // NOTE: This assumes the column names in the JSON match the SQL table column names.
                // For production, you would check if data.Columns are present in the DB schema first.
                foreach (DataColumn column in data.Columns)
                {
                    bulkCopy.ColumnMappings.Add(column.ColumnName, column.ColumnName);
                }

                // Execute the bulk insert
                bulkCopy.WriteToServer(data);
                Console.Write($"\r\t-> Bulk loaded {data.Rows.Count} records...");
            }
        }
    }
}