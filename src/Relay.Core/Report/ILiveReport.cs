namespace Relay.Core.Report;

internal interface ILiveReport : IAsyncDisposable
{
    Task StartAsync(string html, Action<string> log);
    void Publish(Func<string> snapshot, bool final);
}
