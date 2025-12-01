using System.Threading.Channels;

namespace Migrado.Workers.Schedule;

public class ScheduleChannels
{
    public Channel<bool> ScheduleReady { get; } = Channel.CreateBounded<bool>(1);
}
