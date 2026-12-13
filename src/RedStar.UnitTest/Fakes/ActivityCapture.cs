using System.Collections.Concurrent;
using System.Diagnostics;

using RedStar.Base.Telemetry;

namespace RedStar.UnitTest.Fakes;

/// <summary>
/// Captures the RedStar activities started by the code under test, and only those. Create it before the call and
/// dispose it after the assertions.
/// </summary>
/// <remarks>
/// <see cref="ActivitySource.AddActivityListener"/> is process-global and xUnit runs test classes in parallel, so a
/// plain listener also sees activities from other tests: keeping "the last stopped activity" made assertions flaky
/// when another test's activity stopped later. This starts an ambient root activity; activities created during the
/// test become its children through <see cref="Activity.Current"/>, and only activities in the root's trace are kept.
/// </remarks>
internal sealed class ActivityCapture : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly Activity _root;
    private readonly ConcurrentQueue<Activity> _stopped = new();

    public ActivityCapture()
    {
        _root = new Activity("test-scope").SetIdFormat(ActivityIdFormat.W3C).Start();
        var traceId = _root.TraceId;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == RedStarTelemetry.ServiceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.TraceId == traceId ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == traceId)
                {
                    _stopped.Enqueue(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>This test's stopped RedStar activities, in the order they stopped.</summary>
    public IReadOnlyList<Activity> Stopped => [.. _stopped];

    public void Dispose()
    {
        _listener.Dispose();
        _root.Stop();
    }
}
