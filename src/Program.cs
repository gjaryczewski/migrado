using Migrado.Workers.Snapshot;

namespace Migrado;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSnapshotWorker();

        var host = builder.Build();
        host.Run();
    }
}