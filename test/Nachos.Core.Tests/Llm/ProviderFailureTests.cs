using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using Nachos.Core.Llm;
using NSubstitute;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

public sealed class ProviderFailureTests
{
    public static TheoryData<string, Exception, bool> Cases => new()
    {
        { "http 503", new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable), true },
        { "http 429", new HttpRequestException("throttled", null, HttpStatusCode.TooManyRequests), true },
        { "http 408", new HttpRequestException("slow", null, HttpStatusCode.RequestTimeout), true },
        { "http without a status (connection)", new HttpRequestException("refused"), true },
        { "http 400", new HttpRequestException("bad", null, HttpStatusCode.BadRequest), false },
        { "http 401", new HttpRequestException("auth", null, HttpStatusCode.Unauthorized), false },
        { "http 404", new HttpRequestException("no deployment", null, HttpStatusCode.NotFound), false },
        { "client result 500", new ClientResultException(StatusResponse(500)), true },
        { "client result 404", new ClientResultException(StatusResponse(404)), false },
        { "timeout", new TimeoutException(), true },
        { "provider timeout", new TaskCanceledException("timed out"), true },
        { "wrapped 503", new InvalidOperationException("wrapper", new HttpRequestException("down", null, HttpStatusCode.BadGateway)), true },
        { "unrelated", new InvalidOperationException("bad answer"), false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void IsTransient_ClassifiesProviderFailures(string name, Exception exception, bool transient)
    {
        ProviderFailure.IsTransient(exception, CancellationToken.None).ShouldBe(transient, name);
    }

    [Fact]
    public void ACancellationByTheCaller_IsNotTransient()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        ProviderFailure.IsTransient(new TaskCanceledException(), cancelled.Token).ShouldBeFalse();
    }

    public static TheoryData<string, Exception, bool> AuthorizationCases => new()
    {
        { "http 401", new HttpRequestException("auth", null, HttpStatusCode.Unauthorized), true },
        { "client result 403", new ClientResultException(StatusResponse(403)), true },
        { "wrapped 403", new InvalidOperationException("wrapper", new HttpRequestException("rbac", null, HttpStatusCode.Forbidden)), true },
        { "token not acquired", Azure("Azure.Identity.AuthenticationFailedException, Azure.Identity"), true },
        // Azure.Core carries its own copy of the Azure.Identity types; a subclass counts too.
        { "credential unavailable", Azure("Azure.Identity.CredentialUnavailableException, Azure.Core"), true },
        { "http 400", new HttpRequestException("bad", null, HttpStatusCode.BadRequest), false },
        { "http 503", new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable), false },
        { "unrelated", new InvalidOperationException("bad answer"), false },
    };

    [Theory]
    [MemberData(nameof(AuthorizationCases))]
    public void IsAuthorizationFailure_ClassifiesProviderFailures(string name, Exception exception, bool authorization)
    {
        ProviderFailure.IsAuthorizationFailure(exception).ShouldBe(authorization, name);
    }

    public static TheoryData<string, Exception, bool> InputRefusalCases => new()
    {
        { "http 400", new HttpRequestException("bad", null, HttpStatusCode.BadRequest), true },
        { "client result 413", new ClientResultException(StatusResponse(413)), true },
        { "wrapped 422", new InvalidOperationException("wrapper", new HttpRequestException("bad", null, HttpStatusCode.UnprocessableEntity)), true },
        { "http 401", new HttpRequestException("auth", null, HttpStatusCode.Unauthorized), false },
        { "http 403", new HttpRequestException("rbac", null, HttpStatusCode.Forbidden), false },
        { "http 404", new HttpRequestException("no deployment", null, HttpStatusCode.NotFound), false },
        { "http 408", new HttpRequestException("slow", null, HttpStatusCode.RequestTimeout), false },
        { "http 409", new HttpRequestException("conflict", null, HttpStatusCode.Conflict), false },
        { "http 429", new HttpRequestException("throttled", null, HttpStatusCode.TooManyRequests), false },
        { "http 500", new HttpRequestException("error", null, HttpStatusCode.InternalServerError), false },
        { "connection", new HttpRequestException("refused"), false },
        { "timeout", new TimeoutException(), false },
        { "wrong shape", new EmbeddingShapeException("one vector for two texts"), false },
        {
            // The token service answers a refused token request with a 400 of its own.
            "token request refused with 400",
            Azure(
                "Azure.Identity.AuthenticationFailedException, Azure.Identity",
                new HttpRequestException("invalid_client", null, HttpStatusCode.BadRequest)),
            false
        },
        { "timeout around 400", new TimeoutException("slow", Http(400)), false },
        { "timeout around 413", new TimeoutException("slow", new ClientResultException(StatusResponse(413))), false },
        { "timeout around 422", new TimeoutException("slow", Http(422)), false },
        { "cancelled task around 400", new TaskCanceledException("slow", Http(400)), false },
        { "cancelled operation around 400", new OperationCanceledException("stopped", Http(400)), false },
        { "connection error around 400", new HttpRequestException("refused", Http(400)), false },
        { "wrapped timeout around 400", new InvalidOperationException("wrapper", new TimeoutException("slow", Http(400))), false },
        { "400 around a timeout", new HttpRequestException("bad", new TimeoutException(), HttpStatusCode.BadRequest), true },
        { "client result without a status around 400", new ClientResultException("no response", null, Http(400)), true },
        { "aggregate of 400", new AggregateException(Http(400)), true },
        { "aggregate of 400, 413 and 422", new AggregateException(Http(400), Http(413), Http(422)), true },
        { "aggregate of 400 and 401", new AggregateException(Http(400), Http(401)), false },
        { "aggregate of 400 and 503", new AggregateException(Http(400), Http(503)), false },
        { "aggregate of 503 and 400", new AggregateException(Http(503), Http(400)), false },
        { "aggregate of 400 and a timeout", new AggregateException(Http(400), new TimeoutException()), false },
        { "aggregate of 400 and an unrelated error", new AggregateException(Http(400), new InvalidOperationException("bad answer")), false },
        {
            "aggregate of 400 and a token request refused with 400",
            new AggregateException(Http(400), Azure("Azure.Identity.AuthenticationFailedException, Azure.Identity", Http(400))),
            false
        },
        { "empty aggregate", new AggregateException(), false },
        { "wrapped aggregate of 400 and 503", new InvalidOperationException("wrapper", new AggregateException(Http(400), Http(503))), false },
        { "wrapped aggregate of 400 and 422", new InvalidOperationException("wrapper", new AggregateException(Http(400), Http(422))), true },
        { "nested aggregate of 400 and 503", new AggregateException(Http(400), new AggregateException(Http(400), Http(503))), false },
    };

    [Theory]
    [MemberData(nameof(InputRefusalCases))]
    public void IsInputRefusal_ClassifiesProviderFailures(string name, Exception exception, bool refusal)
    {
        ProviderFailure.IsInputRefusal(exception).ShouldBe(refusal, name);
    }

    private static HttpRequestException Http(int status) => new("the provider's text", null, (HttpStatusCode)status);

    /// <summary>By name: Azure.Core and Azure.Identity both define these types, so a compile-time reference is ambiguous.</summary>
    private static Exception Azure(string typeName, Exception? inner = null) =>
        (Exception)Activator.CreateInstance(Type.GetType(typeName, throwOnError: true)!, "no token", inner)!;

    private static PipelineResponse StatusResponse(int status)
    {
        var response = Substitute.For<PipelineResponse>();
        response.Status.Returns(status);
        return response;
    }
}
