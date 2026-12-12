using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Sonic.Core.Abstractions;
using Sonic.Core.Data;
using Sonic.Core.Models;
using Sonic.Core.Services;

namespace Sonic.Core.Tests;

public sealed class QueueSequenceTests : IAsyncLifetime
{
    /// <summary>A pipeline whose downloads finish only when the test says so; records which started and when.</summary>
    private sealed class GatedPipeline : IDownloadPipeline
    {
        public readonly ConcurrentQueue<string> Started = new();
        public readonly ConcurrentDictionary<string, TaskCompletionSource> Gates = new();

        public async Task ExecuteAsync(DownloadItem item, Action<DownloadItem> onProgress, CancellationToken cancellationToken)
        {
            Started.Enqueue(item.Url);
            var gate = Gates.GetOrAdd(item.Url, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            await gate.Task.WaitAsync(cancellationToken);
            item.FilePath = Path.Combine(item.OutputDirectory, "x.mp3");
        }

        public void Finish(string url) => Gates.GetOrAdd(url, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

        public void DeleteWorkingData(Guid id) { }
    }

    private readonly string _root = Directory.CreateTempSubdirectory("sonic-seq").FullName;
    private readonly GatedPipeline _pipeline = new();
    private ServiceProvider _sp = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSonicCore("Sonic-Tests/1.0");
        services.AddSingleton<IAppPaths>(new AppPaths(_root));
        services.AddSingleton<IDownloadPipeline>(_pipeline);
        _sp = services.BuildServiceProvider();
        var settings = _sp.GetRequiredService<ISettingsService>();
        await settings.LoadAsync();
        await settings.UpdateAsync(s => s.MaxConcurrentDownloads = 3);
        await _sp.GetRequiredService<IDatabaseInitializer>().InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var gate in _pipeline.Gates.Values) gate.TrySetResult();
        await _sp.GetRequiredService<IDownloadQueueService>().ShutdownAsync();
        await _sp.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task WaitForStartsAsync(int count)
    {
        for (var i = 0; i < 100 && _pipeline.Started.Count < count; i++) await Task.Delay(50);
        await Task.Delay(200); // anything that shouldn't start would have by now
    }

    [Fact]
    public async Task Items_of_one_sequence_start_in_order_and_leave_a_slot_for_others()
    {
        var queue = _sp.GetRequiredService<IDownloadQueueService>();
        await queue.InitializeAsync();
        var folder = Path.Combine(_root, "out");
        foreach (var n in new[] { 1, 2, 3, 4 })
            await queue.EnqueueAsync(new DownloadRequest { Url = $"https://example.org/{n}", OutputDirectory = folder, SequenceKey = "playlist-a" });

        // Nothing else waits: the playlist uses all three slots, top first.
        await WaitForStartsAsync(3);
        Assert.Equal(["https://example.org/1", "https://example.org/2", "https://example.org/3"], _pipeline.Started.ToArray());

        // Another download arrives: the next free slot goes to it, not to song 4.
        await queue.EnqueueAsync(new DownloadRequest { Url = "https://example.org/other", OutputDirectory = folder });
        _pipeline.Finish("https://example.org/1");
        await WaitForStartsAsync(4);
        Assert.Equal("https://example.org/other", _pipeline.Started.Last());
        Assert.Equal(4, _pipeline.Started.Count);

        // Then the playlist continues in order.
        _pipeline.Finish("https://example.org/2");
        await WaitForStartsAsync(5);
        Assert.Equal("https://example.org/4", _pipeline.Started.Last());
    }
}
