using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Squirrel.Abstractions.Core.Diagnostics;
using Squirrel.Core.Extensions;
using OpenTelemetry.Trace;

namespace Squirrel.Core.Diagnostics;

public class DiagnosticsProvider(IMeterFactory meterFactory, string instrumentationName) : IDiagnosticsProvider
{
    private readonly string? _version = Assembly.GetCallingAssembly().GetName().Version?.ToString();
    private readonly List<ActivityListener> _customListeners = new();

    private ActivitySource? _activitySource;
    private Meter? _meter;

    public string InstrumentationName { get; } = instrumentationName.NotBeEmptyOrNull();

    // https://opentelemetry.io/docs/languages/dotnet/instrumentation/#initialize-tracing
    // https://opentelemetry.io/docs/languages/dotnet/instrumentation/#setting-up-an-activitysource
    // It’s generally recommended to define ActivitySource once per app/service that is been instrumented, but you can instantiate several ActivitySources if that suits your scenario.
    public ActivitySource ActivitySource => _activitySource ??= new ActivitySource(InstrumentationName, _version);

    public Meter Meter => _meter ??= meterFactory.Create(InstrumentationName, _version);

    public void AddCustomActivityListener(ActivityListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);

        _customListeners.Add(listener);

        ActivitySource.AddActivityListener(listener);
    }

    public void AddEmptyListener()
    {
        var emptyListener = new ActivityListener
        {
            // Listen to all sources
            ShouldListenTo = source => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
#pragma warning disable EPC20
                activity.AddTag("service.name", InstrumentationName);
                Console.WriteLine($"Activity Started: {activity}");
#pragma warning restore EPC20
            },
            ActivityStopped = activity =>
            {
#pragma warning disable EPC20
                activity.AddTag("service.name", InstrumentationName);
                Console.WriteLine($"Activity Stopped: {activity}");
#pragma warning restore EPC20
            },
        };

        _customListeners.Add(emptyListener);

        ActivitySource.AddActivityListener(emptyListener);
    }

    // Dispose of all listeners and other resources
    public void Dispose()
    {
        foreach (var listener in _customListeners)
        {
            listener.Dispose();
        }

        _activitySource?.Dispose();
        _meter?.Dispose();
    }
}
