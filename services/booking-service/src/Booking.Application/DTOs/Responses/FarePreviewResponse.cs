namespace Booking.Application.DTOs.Responses;

public class FarePreviewResponse
{
    public int BookingId { get; set; }
    public decimal EstimatedAmount { get; set; }
    public decimal FinalAmount { get; set; }

    /// <summary>Net amount paid so far (null when payment service could not be reached).</summary>
    public decimal? PaidAmount { get; set; }

    /// <summary>Still to pay before check-out.</summary>
    public decimal AmountDue { get; set; }

    /// <summary>Unused prepaid amount the driver can request back.</summary>
    public decimal RefundDue { get; set; }
}