using Nachos.Abstractions.Domain;
using Shouldly;

namespace Nachos.Api.Tests;

/// <summary>
/// A peer whose name has the scope observers' prefix is taken for one, so no request may name a peer so. A change of the
/// id rule that would let one through fails here.
/// </summary>
public sealed class ScopeObserverNameTests : ApiTest
{
    private static readonly string Name = ScopeRecord.ObserverName("team");

    [Theory]
    [InlineData("POST", W + "/peers", """{"id":"$"}""")]
    [InlineData("PUT", W + "/peers/$", "{}")]
    [InlineData("PUT", W + "/peers/$/card", """{"peer_card":["x"]}""")]
    [InlineData("POST", W + "/peers/$/sessions", "{}")]
    [InlineData("POST", W + "/peers/$/representation", "{}")]
    [InlineData("POST", W + "/peers/$/chat", """{"query":"q"}""")]
    [InlineData("POST", W + "/sessions", """{"id":"new","peers":{"$":{}}}""")]
    [InlineData("POST", S + "/peers", """{"$":{}}""")]
    [InlineData("PUT", S + "/peers", """{"$":{}}""")]
    [InlineData("DELETE", S + "/peers", """["$"]""")]
    [InlineData("PUT", S + "/peers/$/config", "{}")]
    [InlineData("POST", M, """{"messages":[{"peer_id":"$","content":"x"}]}""")]
    [InlineData("POST", W + "/conclusions", """{"conclusions":[{"content":"x","observer_id":"$","observed_id":"alice"}]}""")]
    [InlineData("POST", W + "/conclusions", """{"conclusions":[{"content":"x","observer_id":"alice","observed_id":"$"}]}""")]
    [InlineData("POST", "/v3/keys?workspace_id=w&peer_id=$", "{}")]
    public async Task NoRequest_NamesAPeerAsAScopeObserver(string method, string path, string body)
    {
        await SeedSession();

        await Send(new HttpMethod(method), path.Replace("$", Name, StringComparison.Ordinal),
            body.Replace("\"$\"", $"\"{Name}\"", StringComparison.Ordinal), 422);

        (await Post(W + "/peers/list")).GetProperty("total").GetInt32().ShouldBe(0);
    }
}
