using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.StageManager;

namespace Choreography.Transport
{
    public interface IStageManagerChannel : IAsyncDisposable
    {
        PerformerId RemotePerformerId { get; }
        ChannelPurpose Purpose { get; }
        bool IsConnected { get; }
        Task SendAsync(StageManagerMessage message, CancellationToken ct = default);
        IAsyncEnumerable<StageManagerMessage> Receive(CancellationToken ct);
        event Action<IStageManagerChannel> OnDisconnected;
    }
}
