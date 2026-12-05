using EveBoardComputer.Desktop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EveBoardComputer.Tests.Desktop;

public sealed class DesktopStartupTests
{
    private const string RenderTimerError = "Avalonia.Native was not able to start the RenderTimer. Native error code is: -6661";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(-6661)]
    [InlineData(-6670)]
    public void ProbeRetriesBeforeStartingDesktopAndKeepsTheSameHost(int unavailable)
    {
        var engine = new Engine();
        using var host = CreateHost(engine);
        int probes = 0;

        var result = DesktopHost.WithEngine(host, () => MacDisplayStartup.Run(host,
            startDesktop: () =>
            {
                Assert.Equal(3, probes);
                Assert.True(engine.Active);
                Assert.Equal(1, engine.Starts);
                return 42;
            },
            probe: () =>
            {
                Assert.True(engine.Active);
                return ++probes < 3 ? unavailable : 0;
            },
            retryDelay: TimeSpan.Zero));

        Assert.Equal(42, result);
        Assert.False(engine.Active);
    }

    [Fact]
    public void ShutdownWhileWaitingForDisplaySkipsDesktopStartup()
    {
        var engine = new Engine();
        using var host = CreateHost(engine);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        int probes = 0;

        Assert.Equal(0, DesktopHost.WithEngine(host, () => MacDisplayStartup.Run(host,
            startDesktop: () => throw new InvalidOperationException("Desktop should stay closed."),
            probe: () =>
            {
                probes++;
                lifetime.StopApplication();
                return -6661;
            },
            retryDelay: TimeSpan.Zero)));
        Assert.Equal(1, probes);
        Assert.False(engine.Active);
    }

    [Fact]
    public async Task RenderTimerFailureAfterSuccessfulProbeKeepsEngineRunningUntilShutdown()
    {
        var engine = new Engine();
        var log = new StartupLog();
        using var host = CreateHost(engine, log);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var finished = Task.Run(() => DesktopHost.WithEngine(host, () => MacDisplayStartup.Run(host,
            startDesktop: () => throw new InvalidOperationException(RenderTimerError),
            probe: () => 0,
            retryDelay: TimeSpan.Zero)));

        try
        {
            Assert.Same(log.Warning.Task, await Task.WhenAny(log.Warning.Task, finished).WaitAsync(TestTimeout));
            Assert.Contains("engine is running headless", await log.Warning.Task);
            Assert.True(engine.Active);
            Assert.False(finished.IsCompleted);
        }
        finally
        {
            lifetime.StopApplication();
            await finished.WaitAsync(TestTimeout);
        }

        Assert.Equal(0, await finished);
        Assert.Equal(1, engine.Starts);
        Assert.False(engine.Active);
        Assert.Equal(1, log.Count);
    }

    [Fact]
    public void OtherDesktopFailuresStillPropagate()
    {
        using var host = CreateHost(new Engine());
        var failure = new InvalidOperationException("Another startup failure");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => DesktopHost.WithEngine(host,
            () => MacDisplayStartup.Run(host, () => throw failure, () => 0, TimeSpan.Zero))));
    }

    private static IHost CreateHost(Engine engine, StartupLog? log = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddHostedService(_ => engine);
        if (log is not null) builder.Logging.AddProvider(log);
        return builder.Build();
    }

    private sealed class Engine : IHostedService
    {
        internal bool Active { get; private set; }
        internal int Starts { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            Active = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Active = false;
            return Task.CompletedTask;
        }
    }

    private sealed class StartupLog : ILoggerProvider, ILogger
    {
        internal TaskCompletionSource<string> Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count { get; private set; }

        public ILogger CreateLogger(string categoryName) => categoryName == nameof(MacDisplayStartup) ? this : NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Dispose() { }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            Count++;
            Warning.TrySetResult(formatter(state, exception));
        }
    }
}
