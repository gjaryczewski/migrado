// Inside the C# app, the hostname is 'sftp_server' (the service name)
const string SFTP_HOST = "sftp_server"; 
const int SFTP_PORT = 22; 
const string SFTP_USER = "sftpuser";
const string SFTP_PASS = "pass";

using (var client = new Renci.SshNet.SftpClient(SFTP_HOST, SFTP_PORT, SFTP_USER, SFTP_PASS))
{
    client.Connect();
    // The file upload path is relative to the user's home, which maps to the shared volume
    client.UploadFile(
        new FileStream("local_file.txt", FileMode.Open), 
        "/data/uploaded_test.txt"
    );
    client.Disconnect();
}

**Example C# MSSQL Connection:**

```csharp
// Inside the C# app, the hostname is 'db' (the service name)
string connectionString = "Server=db,1433;Database=master;User Id=SA;Password=YourStrongPassword123!;TrustServerCertificate=True;";
// ... use the connection string