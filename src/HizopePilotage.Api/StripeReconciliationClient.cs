using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace HizopePilotage.Api;

/// <summary>
/// Appelle directement l'API Stripe de chaque produit (clé secrète en config, jamais
/// exposée côté Vue) pour le total réellement encaissé, tous canaux confondus, et les
/// virements Stripe vers le compte bancaire. Calcule aussi ce qui revient à Hizope net
/// des frais de service, et garde un court historique de synchro en mémoire (repart à
/// vide au redémarrage, comme InMemoryLogStore côté CMicrolocks — ce n'est pas un
/// historique persistant).
///
/// Produits :
/// - cmicrolocks : config "Stripe:*" — Hizope garde ServiceFeePercent (10 %), le reste est
///   dû à Cécilia.
/// - lovelist : config "LoveList:Stripe:*" — produit 100 % Hizope (abonnements Premium),
///   pas de commission ni de reversement : tout l'encaissé revient à Hizope.
/// </summary>
public class StripeReconciliationClient(HttpClient httpClient, IConfiguration configuration)
{
    private const int MaxSyncLogEntries = 20;
    private static readonly ConcurrentDictionary<string, List<SyncLogEntry>> SyncLogs = new();

    public static readonly string[] Products = ["cmicrolocks", "lovelist"];

    private static string ConfigPrefix(string product) => product switch
    {
        "cmicrolocks" => "Stripe",
        "lovelist" => "LoveList:Stripe",
        _ => throw new ArgumentOutOfRangeException(nameof(product), product, "Produit inconnu."),
    };

    // Part de l'encaissé gardée par Hizope. LoveList : 100 % — aucun reversement à un
    // tiers, donc "frais de service" = tout le brut et "à reverser" = 0.
    private decimal ServiceFeePercentFor(string product) => product switch
    {
        "lovelist" => 100m,
        _ => configuration.GetValue<decimal?>("Stripe:ServiceFeePercent") ?? 10m,
    };

    private string KeyFor(string product, string environment)
    {
        var prefix = ConfigPrefix(product);
        var path = environment switch
        {
            "test" => $"{prefix}:TestSecretKey",
            "live" => $"{prefix}:SecretKey",
            _ => throw new ArgumentOutOfRangeException(nameof(environment), environment, "Environnement inconnu (attendu: test | live)."),
        };
        var key = configuration[path];
        return string.IsNullOrWhiteSpace(key) ? throw new InvalidOperationException($"{path} manquant.") : key;
    }

    public async Task<StripeSummary> GetSummaryAsync(string product, string environment, CancellationToken ct = default)
    {
        var apiKey = KeyFor(product, environment);
        var timestamp = DateTimeOffset.UtcNow;
        var syncKey = $"{product}:{environment}";

        try
        {
            var (totals, failedCount, disputedCount, refundedTotalCents, chargesFetched) = await FetchChargesAsync(apiKey, ct);

            var feePercent = ServiceFeePercentFor(product);
            var totalsDto = totals.ToDictionary(
                kv => kv.Key,
                kv =>
                {
                    // Nos 10% se calculent sur le brut encaissé -- Hizope absorbe les frais Stripe
                    // sur sa propre marge, ça ne change rien à ce qui revient à Cécilia (décision
                    // du 14/09 : "Hizope absorbe les frais Stripe").
                    var serviceFeeCents = (long)Math.Round(kv.Value.GrossCents * feePercent / 100m, MidpointRounding.AwayFromZero);
                    return new StripeCurrencyTotal(
                        ChargesCount: kv.Value.Count,
                        GrossAmount: kv.Value.GrossCents / 100m,
                        ServiceFeeAmount: serviceFeeCents / 100m,
                        StripeFeeAmount: kv.Value.StripeFeeCents / 100m,
                        NetMargin: (serviceFeeCents - kv.Value.StripeFeeCents) / 100m,
                        PayoutDue: (kv.Value.GrossCents - serviceFeeCents) / 100m);
                });

            var alerts = new List<StripeAlert>();
            if (failedCount > 0)
                alerts.Add(new StripeAlert("failed_charges", "warning", $"{failedCount} paiement(s) en échec détecté(s) lors de la dernière synchro."));
            if (disputedCount > 0)
                alerts.Add(new StripeAlert("disputes", "critical", $"{disputedCount} litige(s) (dispute) détecté(s) sur des paiements."));
            if (refundedTotalCents > 0)
                alerts.Add(new StripeAlert("refunds", "info", $"{refundedTotalCents / 100m:0.00} remboursé au total (cumulatif)."));
            foreach (var (currency, total) in totalsDto)
            {
                if (total.NetMargin < 0)
                    alerts.Add(new StripeAlert("negative_margin", "warning",
                        $"Marge nette négative en {currency.ToUpperInvariant()} : les frais Stripe ({total.StripeFeeAmount:0.00}€) dépassent les frais de service retenus ({total.ServiceFeeAmount:0.00}€)."));
            }

            RecordSync(syncKey, new SyncLogEntry(timestamp, "success", chargesFetched, null));

            return new StripeSummary(
                Environment: environment,
                UpdatedAt: timestamp,
                ServiceFeePercent: feePercent,
                Totals: totalsDto,
                ChargesFetched: chargesFetched,
                FailedCount: failedCount,
                DisputedCount: disputedCount,
                RefundedTotal: refundedTotalCents / 100m,
                Alerts: alerts,
                SyncLog: RecentSyncLog(syncKey));
        }
        catch (HttpRequestException ex)
        {
            RecordSync(syncKey, new SyncLogEntry(timestamp, "error", null, ex.Message));
            throw;
        }
    }

    /// <summary>
    /// Virements Stripe -> compte bancaire (payouts) + solde Stripe disponible / en attente
    /// (ce qui partira au prochain virement). Lecture seule : la clé restreinte doit avoir
    /// "Balance: Read" et "Payouts: Read" en plus de "Charges: Read".
    /// </summary>
    public async Task<StripePayouts> GetPayoutsAsync(string product, string environment, int take = 30, CancellationToken ct = default)
    {
        var apiKey = KeyFor(product, environment);

        var balance = await GetStripeAsync(apiKey, "/v1/balance", ct);
        var available = SumByCurrency(balance.GetProperty("available"));
        var pending = SumByCurrency(balance.GetProperty("pending"));

        var limit = Math.Clamp(take, 1, 100);
        var body = await GetStripeAsync(apiKey, $"/v1/payouts?limit={limit}", ct);
        var payouts = body.GetProperty("data").EnumerateArray().Select(p => new StripePayout(
            Id: p.GetProperty("id").GetString()!,
            Amount: p.GetProperty("amount").GetInt64() / 100m,
            Currency: p.GetProperty("currency").GetString()!,
            Status: p.GetProperty("status").GetString()!,
            CreatedAt: DateTimeOffset.FromUnixTimeSeconds(p.GetProperty("created").GetInt64()),
            ArrivalDate: DateTimeOffset.FromUnixTimeSeconds(p.GetProperty("arrival_date").GetInt64()),
            FailureMessage: p.TryGetProperty("failure_message", out var fm) && fm.ValueKind == JsonValueKind.String ? fm.GetString() : null))
            .ToList();

        return new StripePayouts(
            Environment: environment,
            UpdatedAt: DateTimeOffset.UtcNow,
            Available: available,
            Pending: pending,
            Payouts: payouts,
            TotalPaid: payouts.Where(p => p.Status == "paid").Sum(p => p.Amount));
    }

    /// <summary>
    /// Encaissé par mois (UTC) sur les <paramref name="months"/> derniers mois, mois courant inclus
    /// (EUR uniquement). Alimente le chiffre d'affaires par période du Pilotage.
    /// </summary>
    public async Task<StripeMonthly> GetMonthlyAsync(string product, string environment, int months = 12, CancellationToken ct = default)
    {
        var apiKey = KeyFor(product, environment);
        months = Math.Clamp(months, 1, 24);
        var now = DateTimeOffset.UtcNow;
        var firstMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-(months - 1));
        var feePercent = ServiceFeePercentFor(product);

        var buckets = new Dictionary<string, (long Gross, int Count, long StripeFee)>();
        for (var i = 0; i < months; i++) buckets[firstMonth.AddMonths(i).ToString("yyyy-MM")] = (0, 0, 0);

        string? startingAfter = null;
        var createdGte = new DateTimeOffset(firstMonth).ToUnixTimeSeconds();
        for (var page = 0; page < 20; page++)
        {
            var query = $"limit=100&created[gte]={createdGte}&expand[]=data.balance_transaction"
                + (startingAfter is null ? "" : $"&starting_after={Uri.EscapeDataString(startingAfter)}");
            var body = await GetStripeAsync(apiKey, $"/v1/charges?{query}", ct);
            var data = body.GetProperty("data");
            if (data.GetArrayLength() == 0) break;

            foreach (var charge in data.EnumerateArray())
            {
                if (charge.GetProperty("status").GetString() != "succeeded") continue;
                if (charge.GetProperty("currency").GetString() != "eur") continue;
                if (!MatchesEnvironment(charge, environment)) continue;
                var key = DateTimeOffset.FromUnixTimeSeconds(charge.GetProperty("created").GetInt64()).UtcDateTime.ToString("yyyy-MM");
                if (!buckets.TryGetValue(key, out var b)) continue;
                var fee = charge.TryGetProperty("balance_transaction", out var bt) && bt.ValueKind == JsonValueKind.Object
                    ? bt.GetProperty("fee").GetInt64()
                    : 0L;
                buckets[key] = (b.Gross + charge.GetProperty("amount").GetInt64() - charge.GetProperty("amount_refunded").GetInt64(), b.Count + 1, b.StripeFee + fee);
            }

            if (!body.GetProperty("has_more").GetBoolean()) break;
            startingAfter = data[data.GetArrayLength() - 1].GetProperty("id").GetString();
        }

        var list = buckets.OrderBy(kv => kv.Key).Select(kv =>
        {
            var serviceFee = (long)Math.Round(kv.Value.Gross * feePercent / 100m, MidpointRounding.AwayFromZero);
            return new StripeMonthTotal(
                Month: kv.Key,
                ChargesCount: kv.Value.Count,
                GrossAmount: kv.Value.Gross / 100m,
                ServiceFeeAmount: serviceFee / 100m,
                StripeFeeAmount: kv.Value.StripeFee / 100m,
                NetMargin: (serviceFee - kv.Value.StripeFee) / 100m);
        }).ToList();

        return new StripeMonthly(environment, now, feePercent, list);
    }

    /// <summary>
    /// Abonnements Stripe du produit : actifs, par offre, nouveaux / résiliés du mois, historique
    /// des abonnés actifs sur 6 mois et derniers mouvements. Clé restreinte : "Subscriptions: Read".
    /// </summary>
    public async Task<StripeSubscriptions> GetSubscriptionsAsync(string product, string environment, CancellationToken ct = default)
    {
        var apiKey = KeyFor(product, environment);
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        var subs = new List<(string Plan, long UnitCents, string Interval, int Quantity, string Status, DateTimeOffset Created, DateTimeOffset? Canceled)>();
        string? startingAfter = null;
        for (var page = 0; page < 20; page++)
        {
            var query = "status=all&limit=100" + (startingAfter is null ? "" : $"&starting_after={Uri.EscapeDataString(startingAfter)}");
            var body = await GetStripeAsync(apiKey, $"/v1/subscriptions?{query}", ct);
            var data = body.GetProperty("data");
            if (data.GetArrayLength() == 0) break;

            foreach (var sub in data.EnumerateArray())
            {
                // Jamais de données de test dans la vue Production (et inversement).
                if (!MatchesEnvironment(sub, environment)) continue;
                var item = sub.GetProperty("items").GetProperty("data").EnumerateArray().FirstOrDefault();
                if (item.ValueKind != JsonValueKind.Object) continue;
                var price = item.GetProperty("price");
                var unit = price.TryGetProperty("unit_amount", out var ua) && ua.ValueKind == JsonValueKind.Number ? ua.GetInt64() : 0L;
                var interval = price.TryGetProperty("recurring", out var rec) && rec.ValueKind == JsonValueKind.Object
                    ? rec.GetProperty("interval").GetString() ?? "month"
                    : "month";
                var nickname = price.TryGetProperty("nickname", out var nn) && nn.ValueKind == JsonValueKind.String ? nn.GetString() : null;
                var plan = string.IsNullOrWhiteSpace(nickname) ? $"{unit / 100m:0.00} € / {(interval == "year" ? "an" : "mois")}" : nickname!;
                var quantity = item.TryGetProperty("quantity", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 1;
                DateTimeOffset? canceled = sub.TryGetProperty("canceled_at", out var ca) && ca.ValueKind == JsonValueKind.Number
                    ? DateTimeOffset.FromUnixTimeSeconds(ca.GetInt64())
                    : null;
                // Offres de recette/intégration créées par erreur dans le compte live : ignorées en production.
                if (environment == "live" && IsExcludedPlan(plan)) continue;
                subs.Add((plan, unit, interval, quantity, sub.GetProperty("status").GetString()!,
                    DateTimeOffset.FromUnixTimeSeconds(sub.GetProperty("created").GetInt64()), canceled));
            }

            if (!body.GetProperty("has_more").GetBoolean()) break;
            startingAfter = data[data.GetArrayLength() - 1].GetProperty("id").GetString();
        }

        static bool IsActive(string status) => status is "active" or "trialing" or "past_due";
        static decimal Monthly(long unitCents, string interval, int quantity) =>
            unitCents * quantity / 100m / (interval == "year" ? 12m : 1m);

        var plans = subs.GroupBy(s => s.Plan).Select(g =>
        {
            var active = g.Where(s => IsActive(s.Status)).ToList();
            var first = g.First();
            return new StripePlan(
                Plan: g.Key,
                UnitAmount: first.UnitCents / 100m,
                Interval: first.Interval,
                ActiveCount: active.Sum(s => s.Quantity),
                MonthlyRevenue: active.Sum(s => Monthly(s.UnitCents, s.Interval, s.Quantity)),
                NewThisMonth: g.Count(s => s.Created >= monthStart),
                CanceledThisMonth: g.Count(s => s.Canceled is { } c && c >= monthStart));
        }).OrderByDescending(p => p.ActiveCount).ToList();

        var history = new List<StripeActiveAtMonth>();
        for (var i = 5; i >= 0; i--)
        {
            var start = monthStart.AddMonths(-i);
            var end = start.AddMonths(1);
            history.Add(new StripeActiveAtMonth(
                start.ToString("yyyy-MM"),
                subs.Where(s => s.Created < end && (s.Canceled is null || s.Canceled >= end)).Sum(s => s.Quantity)));
        }

        var movements = subs
            .SelectMany(s =>
            {
                var m = new List<StripeMovement> { new(s.Created, s.Plan, "new") };
                if (s.Canceled is { } c) m.Add(new StripeMovement(c, s.Plan, "canceled"));
                return m;
            })
            .OrderByDescending(m => m.At)
            .Take(10)
            .ToList();

        return new StripeSubscriptions(
            Environment: environment,
            UpdatedAt: now,
            ActiveCount: plans.Sum(p => p.ActiveCount),
            MonthlyRecurringRevenue: plans.Sum(p => p.MonthlyRevenue),
            NewThisMonth: plans.Sum(p => p.NewThisMonth),
            CanceledThisMonth: plans.Sum(p => p.CanceledThisMonth),
            Plans: plans,
            ActiveHistory: history,
            Movements: movements);
    }

    // Objet Stripe réellement du bon mode : livemode=true en production, false en test.
    // Sans le champ (anciennes réponses), on ne filtre pas.
    private static bool MatchesEnvironment(JsonElement stripeObject, string environment) =>
        !stripeObject.TryGetProperty("livemode", out var lm) || lm.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
        || lm.GetBoolean() == (environment == "live");

    // Mots-clés (insensibles à la casse) des offres à ignorer en production. Configurable :
    // Stripe:ExcludedPlanKeywords (liste) ; par défaut "integration", "test".
    private bool IsExcludedPlan(string plan)
    {
        var keywords = configuration.GetSection("Stripe:ExcludedPlanKeywords").Get<string[]>() ?? ["integration", "test"];
        return keywords.Any(k => !string.IsNullOrWhiteSpace(k) && plan.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<JsonElement> GetStripeAsync(string apiKey, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
    }

    private static Dictionary<string, decimal> SumByCurrency(JsonElement funds)
    {
        var result = new Dictionary<string, decimal>();
        foreach (var fund in funds.EnumerateArray())
        {
            var currency = fund.GetProperty("currency").GetString()!;
            result[currency] = result.GetValueOrDefault(currency) + fund.GetProperty("amount").GetInt64() / 100m;
        }
        return result;
    }

    private async Task<(Dictionary<string, (long GrossCents, int Count, long StripeFeeCents)> Totals, int FailedCount, int DisputedCount, long RefundedCents, int ChargesFetched)>
        FetchChargesAsync(string apiKey, CancellationToken ct)
    {
        var totals = new Dictionary<string, (long GrossCents, int Count, long StripeFeeCents)>();
        var failedCount = 0;
        var disputedCount = 0;
        long refundedCents = 0;
        var chargesFetched = 0;
        string? startingAfter = null;

        for (var page = 0; page < 10; page++)
        {
            // expand[]=data.balance_transaction : nécessaire pour avoir les vrais frais Stripe
            // (balance_transaction.fee) sans un appel séparé par charge.
            var query = "limit=100&expand[]=data.balance_transaction"
                + (startingAfter is null ? "" : $"&starting_after={Uri.EscapeDataString(startingAfter)}");
            var body = await GetStripeAsync(apiKey, $"/v1/charges?{query}", ct);

            var data = body.GetProperty("data");
            if (data.GetArrayLength() == 0) break;

            foreach (var charge in data.EnumerateArray())
            {
                chargesFetched++;
                var currency = charge.GetProperty("currency").GetString()!;
                var amount = charge.GetProperty("amount").GetInt64();
                var amountRefunded = charge.GetProperty("amount_refunded").GetInt64();
                var status = charge.GetProperty("status").GetString();
                var disputed = charge.TryGetProperty("disputed", out var disputedProp) && disputedProp.GetBoolean();

                if (status == "succeeded")
                {
                    var (grossCents, count, stripeFeeCents) = totals.TryGetValue(currency, out var existing) ? existing : (0L, 0, 0L);
                    var chargeFeeCents = charge.TryGetProperty("balance_transaction", out var bt) && bt.ValueKind == JsonValueKind.Object
                        ? bt.GetProperty("fee").GetInt64()
                        : 0L;
                    totals[currency] = (grossCents + amount - amountRefunded, count + 1, stripeFeeCents + chargeFeeCents);
                }
                else if (status == "failed")
                {
                    failedCount++;
                }

                if (disputed) disputedCount++;
                if (amountRefunded > 0) refundedCents += amountRefunded;
            }

            if (!body.GetProperty("has_more").GetBoolean()) break;
            startingAfter = data[data.GetArrayLength() - 1].GetProperty("id").GetString();
        }

        return (totals, failedCount, disputedCount, refundedCents, chargesFetched);
    }

    private static void RecordSync(string syncKey, SyncLogEntry entry)
    {
        var log = SyncLogs.GetOrAdd(syncKey, _ => []);
        lock (log)
        {
            log.Add(entry);
            if (log.Count > MaxSyncLogEntries) log.RemoveAt(0);
        }
    }

    private static List<SyncLogEntry> RecentSyncLog(string syncKey)
    {
        if (!SyncLogs.TryGetValue(syncKey, out var log)) return [];
        lock (log)
        {
            return [.. log];
        }
    }
}

public record StripeCurrencyTotal(
    int ChargesCount,
    decimal GrossAmount,
    decimal ServiceFeeAmount,
    decimal StripeFeeAmount,
    decimal NetMargin,
    decimal PayoutDue);

public record StripeAlert(string Type, string Severity, string Message);

public record SyncLogEntry(DateTimeOffset Timestamp, string Status, int? ChargesFetched, string? Error);

public record StripeSummary(
    string Environment,
    DateTimeOffset UpdatedAt,
    decimal ServiceFeePercent,
    Dictionary<string, StripeCurrencyTotal> Totals,
    int ChargesFetched,
    int FailedCount,
    int DisputedCount,
    decimal RefundedTotal,
    List<StripeAlert> Alerts,
    List<SyncLogEntry> SyncLog);

public record StripePayout(
    string Id,
    decimal Amount,
    string Currency,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset ArrivalDate,
    string? FailureMessage);

public record StripePayouts(
    string Environment,
    DateTimeOffset UpdatedAt,
    Dictionary<string, decimal> Available,
    Dictionary<string, decimal> Pending,
    List<StripePayout> Payouts,
    decimal TotalPaid);

public record StripeMonthTotal(
    string Month,
    int ChargesCount,
    decimal GrossAmount,
    decimal ServiceFeeAmount,
    decimal StripeFeeAmount,
    decimal NetMargin);

public record StripeMonthly(
    string Environment,
    DateTimeOffset UpdatedAt,
    decimal ServiceFeePercent,
    List<StripeMonthTotal> Months);

public record StripePlan(
    string Plan,
    decimal UnitAmount,
    string Interval,
    int ActiveCount,
    decimal MonthlyRevenue,
    int NewThisMonth,
    int CanceledThisMonth);

public record StripeActiveAtMonth(string Month, int ActiveCount);

public record StripeMovement(DateTimeOffset At, string Plan, string Type);

public record StripeSubscriptions(
    string Environment,
    DateTimeOffset UpdatedAt,
    int ActiveCount,
    decimal MonthlyRecurringRevenue,
    int NewThisMonth,
    int CanceledThisMonth,
    List<StripePlan> Plans,
    List<StripeActiveAtMonth> ActiveHistory,
    List<StripeMovement> Movements);
