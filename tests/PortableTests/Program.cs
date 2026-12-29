using System.Runtime.InteropServices;
using Xunit.Abstractions;
using Xunit.Sdk;

// Use xUnit's own discovery and execution pipeline even on a host without an SDK.
Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.ProcessArchitecture}");
var listener = new Listener();
using var framework = new XunitTestFramework(listener);
using var executor = framework.GetExecutor(typeof(SpscSockets.Tests.ApiTests).Assembly.GetName());
var options = new Options();
executor.RunAll(listener, options, options);
var result = await listener.Result.Task.WaitAsync(TimeSpan.FromMinutes(5));
Console.WriteLine($"Total={result.TestsRun} Failed={result.TestsFailed} Skipped={result.TestsSkipped} Seconds={result.ExecutionTime:F2}");
return result.TestsRun > 0 && result.TestsFailed == 0 && result.TestsSkipped == 0 && !listener.HasErrors ? 0 : 1;

sealed class Options : ITestFrameworkDiscoveryOptions, ITestFrameworkExecutionOptions
{
    private readonly Dictionary<string, object?> _values = new();
    public TValue GetValue<TValue>(string name) => _values.TryGetValue(name, out var value) ? (TValue)value! : default!;
    public void SetValue<TValue>(string name, TValue value) => _values[name] = value;
}

sealed class Listener : Xunit.LongLivedMarshalByRefObject, IMessageSink
{
    internal readonly TaskCompletionSource<ITestAssemblyFinished> Result =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal volatile bool HasErrors;

    public bool OnMessage(IMessageSinkMessage message)
    {
        if (message is ITestResultMessage test)
            Console.WriteLine($"{test.GetType().Name} {test.Test.DisplayName}");
        if (message is IFailureInformation failure)
        {
            HasErrors = true;
            Console.Error.WriteLine(string.Join(Environment.NewLine, failure.Messages));
            Console.Error.WriteLine(string.Join(Environment.NewLine, failure.StackTraces));
        }
        if (message is ITestAssemblyFinished finished) Result.TrySetResult(finished);
        return true;
    }
}
