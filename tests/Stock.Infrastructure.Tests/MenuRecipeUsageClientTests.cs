using System.Net;
using System.Text;
using FluentAssertions;
using Stock.Domain.Errors;
using Stock.Infrastructure.Clients;

namespace Stock.Infrastructure.Tests;

public class MenuRecipeUsageClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return await respond(request);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MenuRecipeUsageClient Client(StubHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://menu.test") });

    [Fact]
    public async Task Returns_the_dishes_of_the_item_and_posts_the_expected_payload()
    {
        var tenant = Guid.NewGuid();
        var item = Guid.NewGuid();
        var handler = new StubHandler(_ => Task.FromResult(Json($$$"""{"usage":{"{{{item}}}":["Pizza","Salad"]}}""")));

        var dishes = await Client(handler).GetDishesUsingAsync(tenant, item);

        dishes.Should().Equal("Pizza", "Salad");
        handler.Request!.Method.Should().Be(HttpMethod.Post);
        handler.Request.RequestUri!.AbsolutePath.Should().Be("/internal/recipes/usage");
        handler.Body.Should().Contain(tenant.ToString()).And.Contain(item.ToString()).And.Contain("restaurant_id");
    }

    [Theory]
    [InlineData("""{"usage":{}}""")]
    [InlineData("""{"usage":null}""")]
    [InlineData("null")]
    public async Task Returns_empty_when_the_item_is_not_listed(string json)
    {
        var handler = new StubHandler(_ => Task.FromResult(Json(json)));

        (await Client(handler).GetDishesUsingAsync(Guid.NewGuid(), Guid.NewGuid())).Should().BeEmpty();
    }

    [Fact]
    public async Task Http_error_status_fails_closed_as_unavailable()
    {
        var handler = new StubHandler(_ => Task.FromResult(Json("{}", HttpStatusCode.InternalServerError)));

        var act = () => Client(handler).GetDishesUsingAsync(Guid.NewGuid(), Guid.NewGuid());

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Unavailable);
    }

    [Fact]
    public async Task Network_failure_timeout_and_bad_json_all_fail_closed()
    {
        var failures = new Func<HttpRequestMessage, Task<HttpResponseMessage>>[]
        {
            _ => throw new HttpRequestException("down"),
            _ => throw new TaskCanceledException("timeout"),
            _ => Task.FromResult(Json("not json")),
        };

        foreach (var failure in failures)
        {
            var act = () => Client(new StubHandler(failure)).GetDishesUsingAsync(Guid.NewGuid(), Guid.NewGuid());
            (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Unavailable);
        }
    }
}
