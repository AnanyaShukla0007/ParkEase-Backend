using System.Net;
using System.Text.Json;
using Booking.Application.Interfaces;

namespace Booking.Infrastructure.Clients;

public class PaymentClient : IPaymentClient
{
    // Payment status values (Payment.Domain.Enums.PaymentStatus)
    private const int Paid = 2;
    private const int Refunded = 4;
    private const int RefundRequested = 5;

    private readonly HttpClient _httpClient;

    public PaymentClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<decimal?> GetNetPaidAsync(int bookingId)
    {
        // Free hosting may be waking the payment service up (429/5xx) - retry for up to ~60s.
        for (var attempt = 0; attempt < 12; attempt++)
        {
            try
            {
                var response = await _httpClient.GetAsync($"/api/v1/payments/booking/{bookingId}");

                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    var root = doc.RootElement;
                    var list = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
                        ? data
                        : root;

                    if (list.ValueKind != JsonValueKind.Array)
                        return 0m;

                    decimal net = 0m;
                    foreach (var p in list.EnumerateArray())
                    {
                        var status = p.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
                        var amount = p.TryGetProperty("amount", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDecimal() : 0m;
                        decimal? refund = p.TryGetProperty("refundAmount", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDecimal() : null;

                        net += status switch
                        {
                            Paid => amount,
                            RefundRequested => amount - (refund ?? 0m),
                            Refunded => amount - (refund ?? amount),
                            _ => 0m
                        };
                    }
                    return net;
                }

                var code = (int)response.StatusCode;
                if (code != 429 && code < 500)
                    return null;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) { }

            await Task.Delay(5000);
        }

        return null;
    }
}
