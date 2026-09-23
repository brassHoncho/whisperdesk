using WhisperDesk_App;
using Xunit;

namespace WhisperDesk.Windows.Tests;

public sealed class ResidentActivationFlowTests
{
    [Fact]
    public void RequestsBeforeAttachmentCoalesceIntoOneUiActivation()
    {
        var queue = new Queue<Action>();
        var activations = 0;
        var flow = new ResidentActivationFlow();
        flow.Request();
        flow.Request();
        flow.Request();

        flow.Attach(action => { queue.Enqueue(action); return true; }, () => activations++);

        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(1, activations);
        Assert.Empty(queue);
    }

    [Fact]
    public void RequestsAfterDeliveryCreateOneNewCoalescedActivation()
    {
        var queue = new Queue<Action>();
        var activations = 0;
        var flow = new ResidentActivationFlow();
        flow.Attach(action => { queue.Enqueue(action); return true; }, () => activations++);
        flow.Request();
        queue.Dequeue()();
        Assert.Equal(1, activations);

        flow.Request();
        flow.Request();

        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(2, activations);
        Assert.Empty(queue);
    }

    [Fact]
    public void ShutdownBeforeQueuedDeliverySuppressesActivation()
    {
        var queue = new Queue<Action>();
        var activations = 0;
        var flow = new ResidentActivationFlow();
        flow.Attach(action => { queue.Enqueue(action); return true; }, () => activations++);
        flow.Request();
        Assert.Single(queue);

        flow.Close();
        queue.Dequeue()();

        Assert.Equal(0, activations);
        flow.Request();
        Assert.Empty(queue);
    }

    [Fact]
    public void ActivationOwnerCanOnlyBeAttachedOnce()
    {
        var flow = new ResidentActivationFlow();
        flow.Attach(_ => true, () => { });

        Assert.Throws<InvalidOperationException>(() => flow.Attach(_ => true, () => { }));
    }

    [Fact]
    public void EnqueueRejectionPreservesPendingUntilNextRequestWithoutAutomaticRetry()
    {
        var queue = new Queue<Action>();
        var enqueueCalls = 0;
        var activations = 0;
        var flow = new ResidentActivationFlow();
        flow.Request();
        flow.Attach(action =>
        {
            enqueueCalls++;
            if (enqueueCalls == 1) return false;
            queue.Enqueue(action);
            return true;
        }, () => activations++);

        Assert.Equal(1, enqueueCalls);
        Assert.Empty(queue);
        Assert.Equal(0, activations);

        flow.Request();

        Assert.Equal(2, enqueueCalls);
        Assert.Single(queue);
        queue.Dequeue()();
        Assert.Equal(1, activations);
        Assert.Empty(queue);
    }
}
