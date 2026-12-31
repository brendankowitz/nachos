using System.Reflection;

namespace Nachos.Core.Tests.Worker;

/// <summary>A store of which one method fails and every other call goes to the real one.</summary>
/// <typeparam name="TStore">The store interface.</typeparam>
public class FailingCall<TStore> : DispatchProxy
    where TStore : class
{
    private TStore _inner = null!;
    private string _method = null!;
    private Exception _failure = null!;

    /// <param name="inner">The real store.</param>
    /// <param name="method">The name of the method that fails; it returns a task.</param>
    /// <param name="failure">What it throws.</param>
    internal static TStore Create(TStore inner, string method, Exception failure)
    {
        var proxy = Create<TStore, FailingCall<TStore>>();
        var self = (FailingCall<TStore>)(object)proxy;
        (self._inner, self._method, self._failure) = (inner, method, failure);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod!.Name == _method ? throw _failure : targetMethod.Invoke(_inner, args);
}
