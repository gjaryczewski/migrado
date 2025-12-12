using System;
using System.Data;
using System.Data.SQLite;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

/// <summary>
/// Implements a simple, durable, and persistent queue/channel using SQLite.
/// Designed for a high-concurrency 'many writers' and a single, durable 'one reader' scenario.
/// It uses two tables per channel: one for the active queue and one for message history.
/// </summary>
public class SQLiteDurableChannel
{
    // --- Configuration Constants ---
    
    // The name of the SQLite database file.
    private const string DatabaseFileName = "DurableChannel.sqlite";
    
    // The name prefix for the active message queue table.
    private const string ActiveQueueTablePrefix = "ActiveQueue_";
    
    // The name prefix for the processed message history table.
    private const string HistoryLogTablePrefix = "HistoryLog_";
    
    // The channel/queue name this instance will manage.
    private readonly string _channelName;
    
    // The full table names for this specific channel.
    private readonly string _activeQueueTableName;
    private readonly string _historyLogTableName;
    
    // The connection string for SQLite.
    private readonly string _connectionString;
    
    // Lock for database initialization (CREATE TABLE operations).
    private static readonly SemaphoreSlim _initLock = new SemaphoreSlim(1, 1);
    
    /// <summary>
    /// Initializes a new instance of the <see cref="SQLiteDurableChannel"/> class.
    /// </summary>
    /// <param name="channelName">The logical name of the channel (e.g., "EmailTasks" or "OrderEvents").</param>
    public SQLiteDurableChannel(string channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
        {
            throw new ArgumentException("Channel name cannot be null or empty.", nameof(channelName));
        }
        
        _channelName = channelName;
        _activeQueueTableName = ActiveQueueTablePrefix + channelName;
        _historyLogTableName = HistoryLogTablePrefix + channelName;
        _connectionString = $"Data Source={DatabaseFileName};Version=3;Pooling=True;Max Pool Size=200;Synchronous=Full;";
        
        // Ensure database tables are created on startup.
        InitializeDatabase();
    }
    
    /// <summary>
    /// Ensures the SQLite database file and the required tables for the channel exist.
    /// Uses an exclusive lock to prevent concurrent table creation issues.
    /// </summary>
    private void InitializeDatabase()
    {
        _initLock.Wait();
        try
        {
            // Creates the database file if it doesn't exist.
            SQLiteConnection.CreateFile(DatabaseFileName);
            
            using (var connection = new SQLiteConnection(_connectionString))
            {
                connection.Open();
                
                // 1. Create the Active Queue Table
                // MessageText is TEXT for the payload.
                // InsertTime is indexed to maintain FIFO order and speed up lookups.
                var createActiveTableSql = $@"
                    CREATE TABLE IF NOT EXISTS [{_activeQueueTableName}] (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        MessageText TEXT NOT NULL,
                        InsertTime DATETIME NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS IDX_InsertTime_{_activeQueueTableName} ON [{_activeQueueTableName}] (InsertTime);
                ";
                using (var command = new SQLiteCommand(createActiveTableSql, connection))
                {
                    command.ExecuteNonQuery();
                }

                // 2. Create the History Log Table
                // Used to preserve processed messages.
                var createHistoryTableSql = $@"
                    CREATE TABLE IF NOT EXISTS [{_historyLogTableName}] (
                        Id INTEGER PRIMARY KEY, -- Reusing the Id from the active queue for traceability
                        MessageText TEXT NOT NULL,
                        InsertTime DATETIME NOT NULL,
                        ProcessedTime DATETIME NOT NULL
                    );
                ";
                using (var command = new SQLiteCommand(createHistoryTableSql, connection))
                {
                    command.ExecuteNonQuery();
                }
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    /// <summary>
    /// Writes a new message to the channel's active queue.
    /// This method is designed to be called by multiple concurrent writers.
    /// </summary>
    /// <param name="message">The message payload as a string.</param>
    public void Write(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            throw new ArgumentException("Message cannot be null or empty.", nameof(message));
        }

        var sql = $@"
            INSERT INTO [{_activeQueueTableName}] (MessageText, InsertTime)
            VALUES (@MessageText, @InsertTime);
        ";
        
        using (var connection = new SQLiteConnection(_connectionString))
        {
            connection.Open();
            using (var command = new SQLiteCommand(sql, connection))
            {
                // Use a transaction for maximum write durability and speed
                using (var transaction = connection.BeginTransaction())
                {
                    command.Parameters.AddWithValue("@MessageText", message);
                    command.Parameters.AddWithValue("@InsertTime", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                    command.ExecuteNonQuery();
                    transaction.Commit();
                }
            }
        }
    }
    
    /// <summary>
    /// Represents a message read from the queue, including its database ID.
    /// </summary>
    public class ChannelMessage
    {
        /// <summary>The unique ID from the database.</summary>
        public long Id { get; set; }
        /// <summary>The message payload.</summary>
        public string MessageText { get; set; }
        /// <summary>The time the message was originally written to the queue (UTC).</summary>
        public DateTime InsertTime { get; set; }
    }

    /// <summary>
    /// Reads and removes the oldest available message from the active queue in a single transaction.
    /// This is the consumer's method, designed for a single reader to ensure strict FIFO and prevent race conditions.
    /// </summary>
    /// <returns>A <see cref="ChannelMessage"/> if a message is available; otherwise, null.</returns>
    public ChannelMessage ReadAndCommit()
    {
        using (var connection = new SQLiteConnection(_connectionString))
        {
            connection.Open();
            
            // Use a transaction for the SELECT, INSERT (to history), and DELETE sequence.
            // This is crucial for ACID compliance in the single-reader scenario.
            using (var transaction = connection.BeginTransaction())
            {
                try
                {
                    // 1. SELECT: Get the oldest message (min Id, which is guaranteed by AUTOINCREMENT to be FIFO).
                    // We LOCK/FOR UPDATE implicitly by running this inside a transaction, but we also use 
                    // LIMIT 1 for efficiency.
                    var selectSql = $@"
                        SELECT Id, MessageText, InsertTime 
                        FROM [{_activeQueueTableName}] 
                        ORDER BY Id ASC 
                        LIMIT 1;
                    ";
                    
                    ChannelMessage message = null;
                    using (var selectCommand = new SQLiteCommand(selectSql, connection, transaction))
                    {
                        using (var reader = selectCommand.ExecuteReader())
                        {
                            if (reader.Read())
                            {
                                message = new ChannelMessage
                                {
                                    Id = reader.GetInt64(0),
                                    MessageText = reader.GetString(1),
                                    InsertTime = DateTime.Parse(reader.GetString(2)).ToUniversalTime()
                                };
                            }
                        }
                    }

                    if (message == null)
                    {
                        // No message found, commit the read-only transaction (or just dispose it).
                        transaction.Commit();
                        return null;
                    }

                    // 2. INSERT: Move the message to the History Log table.
                    var historySql = $@"
                        INSERT INTO [{_historyLogTableName}] (Id, MessageText, InsertTime, ProcessedTime)
                        VALUES (@Id, @MessageText, @InsertTime, @ProcessedTime);
                    ";
                    using (var historyCommand = new SQLiteCommand(historySql, connection, transaction))
                    {
                        historyCommand.Parameters.AddWithValue("@Id", message.Id);
                        historyCommand.Parameters.AddWithValue("@MessageText", message.MessageText);
                        historyCommand.Parameters.AddWithValue("@InsertTime", message.InsertTime.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                        historyCommand.Parameters.AddWithValue("@ProcessedTime", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"));
                        historyCommand.ExecuteNonQuery();
                    }

                    // 3. DELETE: Remove the message from the active queue.
                    var deleteSql = $@"
                        DELETE FROM [{_activeQueueTableName}] 
                        WHERE Id = @Id;
                    ";
                    using (var deleteCommand = new SQLiteCommand(deleteSql, connection, transaction))
                    {
                        deleteCommand.Parameters.AddWithValue("@Id", message.Id);
                        deleteCommand.ExecuteNonQuery();
                    }

                    // All steps succeeded, commit the transaction. Message is now safely in history.
                    transaction.Commit();
                    return message;
                }
                catch (Exception)
                {
                    // Rollback on any failure to ensure the message remains in the active queue.
                    // The consuming process can then retry.
                    transaction.Rollback();
                    throw; // Re-throw the exception for the consumer to handle.
                }
            }
        }
    }
}

// NOTE: To use this class, you must include the System.Data.SQLite library 
// (e.g., via NuGet: `Install-Package System.Data.SQLite.Core`).
// The InsertTime uses a string format compatible with SQLite's DATETIME affinity.