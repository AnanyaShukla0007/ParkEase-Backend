namespace Booking.Application.Interfaces;

public interface IPaymentClient
{
    /// <summary>
    /// Net amount kept for a booking (paid minus refunds).
    /// Returns null if the payment service could not be reached.
    /// </summary>
    Task<decimal?> GetNetPaidAsync(int bookingId);
}
