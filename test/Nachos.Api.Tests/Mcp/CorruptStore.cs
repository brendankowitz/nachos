using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Api.Tests.Auth;
using Nachos.DataLayer.InMemory;

namespace Nachos.Api.Tests.Mcp;

#pragma warning disable CA1852 // DispatchProxy derives from this class.
/// <summary>
/// The in-memory store as a provider that keeps JSON as text would answer once that text is damaged. It reads the text as the
/// SQL provider does, with <c>JsonNode.Parse</c>, which fails at once only when the text is not JSON at all.
/// </summary>
internal class CorruptStore : DispatchProxy
#pragma warning restore CA1852
{
    private object _inner = null!;
    private Damage _damage = null!;

    /// <summary>
    /// The stored text met by every read from now on, or null while the store is in order. Text that can be parsed is the
    /// metadata of the newest message in a list.
    /// </summary>
    internal sealed class Damage
    {
        internal string? Text { get; set; }
    }

    internal static Damage AddTo(AuthHost host)
    {
        var damage = new Damage();
        var services = host.ServicesOverride!;
        host.ServicesOverride = collection =>
        {
            services(collection);
            collection.AddSingleton(provider => (IMemoryStore)(object)Wrap(typeof(IMemoryStore),
                new InMemoryMemoryStore(provider.GetRequiredService<TimeProvider>()), damage));
        };
        return damage;
    }

    private static CorruptStore Wrap(Type type, object inner, Damage damage)
    {
        var proxy = (CorruptStore)Create(type, typeof(CorruptStore));
        (proxy._inner, proxy._damage) = (inner, damage);
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var result = targetMethod!.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        if (_inner is IMemoryStore)
        {
            return targetMethod.ReturnType.IsInterface ? Wrap(targetMethod.ReturnType, result!, _damage) : result;
        }

        if (_damage.Text is not { } text)
        {
            return result;
        }

        var read = JsonNode.Parse(text)!.AsObject();
        return result is Task<Page<MessageRecord>> page ? InNewest(page, read) : result;
    }

    private static async Task<Page<MessageRecord>> InNewest(Task<Page<MessageRecord>> read, JsonObject metadata)
    {
        var page = await read;
        var newest = page.Items.Max(message => message.Seq);
        return page with { Items = [.. page.Items.Select(message => message.Seq == newest ? message with { Metadata = metadata } : message)] };
    }
}
