using System.Threading.Channels;

namespace Migrado.Workers.Snapshot;

public class SnapshotChannels
{
    public Channel<string> SnapshotReady { get; } = Channel.CreateBounded<string>(1);

    public Channel<bool> ExportCompleted { get; } = Channel.CreateBounded<bool>(1);
}
