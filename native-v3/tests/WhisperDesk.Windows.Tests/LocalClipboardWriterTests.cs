using Windows.ApplicationModel.DataTransfer;
using WhisperDesk.Core;
using WhisperDesk.Windows;
using Xunit;

public sealed class LocalClipboardWriterTests
{
    [Fact]
    public async Task PublishesExactTextWithPrivateOptionsThenFlushes()
    {
        const string text = "  Héllo, 世界\r\nsecond line\n  trailing  ";
        var lifetime = new TerminalOperations();
        var order = new List<string>();
        DataPackage? publishedPackage = null;
        ClipboardContentOptions? publishedOptions = null;
        var writer = new LocalClipboardWriter(
            lifetime,
            (package, options) =>
            {
                order.Add("publish");
                publishedPackage = package;
                publishedOptions = options;
                return true;
            },
            () => order.Add("flush"));

        var result = writer.Write(text);

        Assert.Equal(LocalClipboardWriteStatus.Copied, result);
        Assert.Equal(new[] { "publish", "flush" }, order);
        Assert.NotNull(publishedPackage);
        Assert.NotNull(publishedOptions);
        Assert.False(publishedOptions.IsAllowedInHistory);
        Assert.False(publishedOptions.IsRoamable);
        var view = publishedPackage.GetView();
        Assert.Equal(new[] { StandardDataFormats.Text }, view.AvailableFormats);
        Assert.Equal(text, await view.GetTextAsync());
    }

    [Fact]
    public void BusyPublicationDoesNotFlush()
    {
        var flushes = 0;
        var writer = new LocalClipboardWriter(new TerminalOperations(), (_, _) => false, () => flushes++);

        Assert.Equal(LocalClipboardWriteStatus.Busy, writer.Write("text"));
        Assert.Equal(0, flushes);
    }

    [Fact]
    public void PublicationExceptionReturnsSanitizedUnavailableStatus()
    {
        var flushes = 0;
        var writer = new LocalClipboardWriter(
            new TerminalOperations(),
            (_, _) => throw new InvalidOperationException("secret device and path details"),
            () => flushes++);

        Assert.Equal(LocalClipboardWriteStatus.Unavailable, writer.Write("private input"));
        Assert.Equal(0, flushes);
    }

    [Fact]
    public void FlushExceptionReportsCopiedWithoutRetryingPublication()
    {
        var publications = 0;
        var flushes = 0;
        var writer = new LocalClipboardWriter(
            new TerminalOperations(),
            (_, _) => { publications++; return true; },
            () => { flushes++; throw new InvalidOperationException("secret flush details"); });

        Assert.Equal(LocalClipboardWriteStatus.CopiedPersistenceUnconfirmed, writer.Write("private input"));
        Assert.Equal(1, publications);
        Assert.Equal(1, flushes);
    }

    [Fact]
    public void WrongThreadReturnsUnavailableBeforeCallingDelegates()
    {
        var publications = 0;
        var flushes = 0;
        var writer = new LocalClipboardWriter(
            new TerminalOperations(),
            (_, _) => { publications++; return true; },
            () => flushes++);
        LocalClipboardWriteStatus? result = null;
        var thread = new Thread(() => result = writer.Write("private input"));

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));

        Assert.Equal(LocalClipboardWriteStatus.Unavailable, result);
        Assert.Equal(0, publications);
        Assert.Equal(0, flushes);
    }

    [Fact]
    public async Task ClosedLifetimeReturnsUnavailableBeforeCallingDelegates()
    {
        var lifetime = new TerminalOperations();
        await lifetime.CloseAsync();
        var publications = 0;
        var flushes = 0;
        var writer = new LocalClipboardWriter(
            lifetime,
            (_, _) => { publications++; return true; },
            () => flushes++);

        Assert.Equal(LocalClipboardWriteStatus.Unavailable, writer.Write("private input"));
        Assert.Equal(0, publications);
        Assert.Equal(0, flushes);
    }

    [Fact]
    public async Task LifetimeLeaseIsHeldUntilSynchronousFlushCompletes()
    {
        var lifetime = new TerminalOperations();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        LocalClipboardWriteStatus? result = null;
        Exception? threadError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var writer = new LocalClipboardWriter(
                    lifetime,
                    (_, _) => true,
                    () =>
                    {
                        entered.Set();
                        release.Wait(TimeSpan.FromSeconds(10));
                    });
                result = writer.Write("private input");
            }
            catch (Exception error) { threadError = error; }
        });

        try
        {
            thread.Start();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var close = lifetime.CloseAsync();
            Assert.False(close.IsCompleted);
            release.Set();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
            await close;
        }
        finally
        {
            release.Set();
            if (thread.IsAlive) thread.Join(TimeSpan.FromSeconds(10));
        }

        Assert.Null(threadError);
        Assert.Equal(LocalClipboardWriteStatus.Copied, result);
    }
}
