using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using HizopePilotage.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HizopePilotage.Api.Tests;

public class StripeMonthlyAndSubscriptionsTests
{
    private static WebApplicationFactory<Program> CreateFactory(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new FakeUpstreamHandler(respond);
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LoveList:Stripe:SecretKey", "sk_live_fake");
            builder.UseSetting("Stripe:SecretKey", "sk_live_fake");
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient<StripeReconciliationClient>(client =>
                        client.BaseAddress = new Uri("https://fake-stripe.test"))
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task GetMonthly_GroupsSucceededEurChargesByMonth()
    {
        var thisMonth = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var factory = CreateFactory(_ => Json($$"""
        {
            "data": [
                { "id": "ch_1", "currency": "eur", "amount": 1000, "amount_refunded": 0, "status": "succeeded", "created": {{thisMonth}}, "balance_transaction": { "fee": 40 } },
                { "id": "ch_2", "currency": "eur", "amount": 500, "amount_refunded": 100, "status": "succeeded", "created": {{thisMonth}}, "balance_transaction": { "fee": 20 } },
                { "id": "ch_3", "currency": "eur", "amount": 900, "amount_refunded": 0, "status": "failed", "created": {{thisMonth}} }
            ],
            "has_more": false
        }
        """));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/stripe/lovelist/monthly?months=6");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var months = body.GetProperty("months");
        Assert.Equal(6, months.GetArrayLength());
        var last = months[5];
        Assert.Equal(2, last.GetProperty("chargesCount").GetInt32());
        Assert.Equal(14m, last.GetProperty("grossAmount").GetDecimal());
        Assert.Equal(0.60m, last.GetProperty("stripeFeeAmount").GetDecimal());
        Assert.Equal(0, months[0].GetProperty("chargesCount").GetInt32());
    }

    [Fact]
    public async Task GetSubscriptions_CountsActiveNewAndCanceledPerPlan()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var old = DateTimeOffset.UtcNow.AddMonths(-3).ToUnixTimeSeconds();
        var factory = CreateFactory(_ => Json($$"""
        {
            "data": [
                { "id": "sub_1", "status": "active", "created": {{now}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 299, "nickname": "LoveList solo", "recurring": { "interval": "month" } } } ] } },
                { "id": "sub_2", "status": "active", "created": {{old}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 499, "nickname": "LoveList duo", "recurring": { "interval": "month" } } } ] } },
                { "id": "sub_3", "status": "canceled", "created": {{old}}, "canceled_at": {{now}},
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 499, "nickname": "LoveList duo", "recurring": { "interval": "month" } } } ] } }
            ],
            "has_more": false
        }
        """));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/stripe/lovelist/subscriptions");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("activeCount").GetInt32());
        Assert.Equal(7.98m, body.GetProperty("monthlyRecurringRevenue").GetDecimal());
        Assert.Equal(1, body.GetProperty("newThisMonth").GetInt32());
        Assert.Equal(1, body.GetProperty("canceledThisMonth").GetInt32());
        Assert.Equal(2, body.GetProperty("plans").GetArrayLength());
        Assert.Equal(6, body.GetProperty("activeHistory").GetArrayLength());
        Assert.Equal(2, body.GetProperty("activeHistory")[5].GetProperty("activeCount").GetInt32());
    }

    [Fact]
    public async Task GetSubscriptions_WithUnknownProduct_Returns404()
    {
        var factory = CreateFactory(_ => Json("""{ "data": [], "has_more": false }"""));
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/api/stripe/inconnu/subscriptions");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetSubscriptions_IgnoresTestModeAndIntegrationPlans_InLive()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var factory = CreateFactory(_ => Json($$"""
        {
            "data": [
                { "id": "sub_1", "status": "active", "livemode": true, "created": {{now}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 499, "nickname": "LoveList Premium mensuel", "recurring": { "interval": "month" } } } ] } },
                { "id": "sub_2", "status": "active", "livemode": false, "created": {{now}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 499, "nickname": "LoveList Premium mensuel", "recurring": { "interval": "month" } } } ] } },
                { "id": "sub_3", "status": "active", "livemode": true, "created": {{now}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 4990, "nickname": "LoveList Premium integration annuel", "recurring": { "interval": "year" } } } ] } }
            ],
            "has_more": false
        }
        """));
        using var client = factory.CreateClient();

        var body = await (await client.GetAsync("/api/stripe/lovelist/subscriptions")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(1, body.GetProperty("activeCount").GetInt32());
        Assert.Single(body.GetProperty("plans").EnumerateArray());
    }

    [Fact]
    public async Task GetSubscriptions_OnlyFakeData_ReturnsEmpty()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var factory = CreateFactory(_ => Json($$"""
        {
            "data": [
                { "id": "sub_3", "status": "active", "livemode": false, "created": {{now}}, "canceled_at": null,
                  "items": { "data": [ { "quantity": 1, "price": { "unit_amount": 499, "nickname": "LoveList Premium mensuel", "recurring": { "interval": "month" } } } ] } }
            ],
            "has_more": false
        }
        """));
        using var client = factory.CreateClient();

        var body = await (await client.GetAsync("/api/stripe/lovelist/subscriptions")).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(0, body.GetProperty("activeCount").GetInt32());
        Assert.Empty(body.GetProperty("movements").EnumerateArray());
    }
}
