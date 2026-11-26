using Payment.Application.DTOs;
using Payment.Application.Interfaces;
using Payment.Application.Validators;
using Payment.Domain.Enums;
using PaymentEntity = Payment.Domain.Entities.Payment;

namespace Payment.Application.Services;

public class PaymentService : IPaymentService
{
    private readonly IPaymentRepository _paymentRepository;
    private readonly IBookingPaymentClient _bookingClient;

    public PaymentService(
        IPaymentRepository paymentRepository,
        IBookingPaymentClient bookingClient)
    {
        _paymentRepository = paymentRepository;
        _bookingClient = bookingClient;
    }

    public async Task<PaymentResponse> CreateAsync(CreatePaymentRequest request)
    {
        var errors = CreatePaymentValidator.Validate(request);

        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join(" | ", errors));

        var payment = new PaymentEntity
        {
            BookingId = request.BookingId,
            UserId = request.UserId,
            Amount = request.Amount,
            Currency = request.Currency.Trim().ToUpperInvariant(),
            PaymentMethod = request.PaymentMethod,
            Status = PaymentStatus.Pending,
            Notes = request.Notes,
            CreatedAtUtc = DateTime.UtcNow
        };

        var saved = await _paymentRepository.AddAsync(payment);
        return Map(saved);
    }

    public async Task<PaymentResponse?> GetByIdAsync(int id)
    {
        var payment = await _paymentRepository.GetByIdAsync(id);
        return payment is null ? null : Map(payment);
    }

    public async Task<List<PaymentResponse>> GetByBookingIdAsync(int bookingId)
        => (await _paymentRepository.GetByBookingIdAsync(bookingId)).Select(Map).ToList();

    public async Task<List<PaymentResponse>> GetByUserIdAsync(int userId)
        => (await _paymentRepository.GetByUserIdAsync(userId)).Select(Map).ToList();

    public async Task<List<PaymentResponse>> GetAllAsync()
        => (await _paymentRepository.GetAllAsync()).Select(Map).ToList();

    public async Task<PaymentResponse> ProcessAsync(int id, ProcessPaymentRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TransactionReference))
            throw new InvalidOperationException("TransactionReference is required.");

        var payment = await _paymentRepository.GetByIdAsync(id)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status == PaymentStatus.Paid)
            throw new InvalidOperationException("Payment is already processed.");

        if (payment.Status == PaymentStatus.Refunded)
            throw new InvalidOperationException("Refunded payment cannot be processed again.");

        payment.Status = PaymentStatus.Paid;
        payment.TransactionReference = request.TransactionReference.Trim();
        payment.ProviderReference = string.IsNullOrWhiteSpace(request.ProviderReference)
            ? payment.ProviderReference
            : request.ProviderReference.Trim();
        payment.Notes = string.IsNullOrWhiteSpace(request.Notes)
            ? payment.Notes
            : request.Notes.Trim();
        payment.PaidAtUtc = DateTime.UtcNow;
        payment.UpdatedAtUtc = DateTime.UtcNow;

        await _paymentRepository.UpdateAsync(payment);
        return Map(payment);
    }

    public async Task<PaymentResponse> FailAsync(int id, FailPaymentRequest request)
    {
        var payment = await _paymentRepository.GetByIdAsync(id)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status == PaymentStatus.Paid)
            throw new InvalidOperationException("Paid payment cannot be marked as failed.");

        if (payment.Status == PaymentStatus.Refunded)
            throw new InvalidOperationException("Refunded payment cannot be marked as failed.");

        payment.Status = PaymentStatus.Failed;
        payment.Notes = string.IsNullOrWhiteSpace(request.Reason)
            ? payment.Notes
            : request.Reason.Trim();
        payment.UpdatedAtUtc = DateTime.UtcNow;

        await _paymentRepository.UpdateAsync(payment);
        return Map(payment);
    }

    /// <summary>
    /// Driver asks for a refund. The amount is calculated here (never trusted from the client)
    /// and the request waits for an admin to approve or reject it.
    /// </summary>
    public async Task<PaymentResponse> RefundAsync(int id, RefundPaymentRequest request)
    {
        var payment = await _paymentRepository.GetByIdAsync(id)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status == PaymentStatus.RefundRequested)
            throw new InvalidOperationException("A refund request for this payment is already waiting for admin approval.");

        if (payment.Status != PaymentStatus.Paid)
            throw new InvalidOperationException("Only paid payments can be refunded.");

        var booking = await _bookingClient.GetBookingAsync(payment.BookingId)
            ?? throw new InvalidOperationException("Booking details are required before refund.");

        var bookingPayments = await _paymentRepository.GetByBookingIdAsync(payment.BookingId);
        var refundAmount = GetRefundAmount(payment, booking, bookingPayments);

        payment.Status = PaymentStatus.RefundRequested;
        payment.RefundAmount = refundAmount;
        payment.RefundReason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        payment.RefundRequestedAtUtc = DateTime.UtcNow;
        payment.UpdatedAtUtc = DateTime.UtcNow;

        await _paymentRepository.UpdateAsync(payment);
        return Map(payment);
    }

    public async Task<List<PaymentResponse>> GetRefundRequestsAsync()
        => (await _paymentRepository.GetAllAsync())
            .Where(p => p.Status == PaymentStatus.RefundRequested)
            .OrderBy(p => p.RefundRequestedAtUtc)
            .Select(Map)
            .ToList();

    public async Task<PaymentResponse> ApproveRefundAsync(int id)
    {
        var payment = await _paymentRepository.GetByIdAsync(id)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status != PaymentStatus.RefundRequested)
            throw new InvalidOperationException("This payment has no pending refund request.");

        payment.Status = PaymentStatus.Refunded;
        payment.RefundedAtUtc = DateTime.UtcNow;
        payment.UpdatedAtUtc = DateTime.UtcNow;
        payment.Notes = $"Refund of {payment.RefundAmount ?? payment.Amount:0.##} {payment.Currency} approved by admin.";

        await _paymentRepository.UpdateAsync(payment);
        return Map(payment);
    }

    public async Task<PaymentResponse> RejectRefundAsync(int id, RefundPaymentRequest request)
    {
        var payment = await _paymentRepository.GetByIdAsync(id)
            ?? throw new KeyNotFoundException("Payment not found.");

        if (payment.Status != PaymentStatus.RefundRequested)
            throw new InvalidOperationException("This payment has no pending refund request.");

        payment.Status = PaymentStatus.Paid;
        payment.RefundAmount = null;
        payment.RefundRequestedAtUtc = null;
        payment.UpdatedAtUtc = DateTime.UtcNow;
        payment.Notes = "Refund request rejected by admin" +
                        (string.IsNullOrWhiteSpace(request.Reason) ? "." : $": {request.Reason.Trim()}");

        await _paymentRepository.UpdateAsync(payment);
        return Map(payment);
    }

    /// <summary>
    /// Refund rules:
    ///  - Cancelled before check-in: full refund only if cancelled within 15 minutes of booking.
    ///  - After check-out: refund of unused prepaid time (paid more than the final fare).
    /// The "half price for 30 minutes or less" rule is part of the fare itself, so leaving early
    /// automatically shows up here as unused prepaid time.
    /// </summary>
    private static decimal GetRefundAmount(
        PaymentEntity payment,
        BookingLookupResponse booking,
        List<PaymentEntity> bookingPayments)
    {
        if (booking.IsCancelled && booking.CheckInTimeUtc is null)
        {
            var cancelledAt = booking.UpdatedAtUtc ?? DateTime.UtcNow;
            var minutesFromReservation = (cancelledAt - booking.CreatedAtUtc).TotalMinutes;

            if (minutesFromReservation <= 15)
                return payment.Amount;

            throw new InvalidOperationException(
                "Cancellation refunds are only available if you cancel within 15 minutes of making the booking.");
        }

        if (!booking.IsCompleted || booking.CheckInTimeUtc is null || booking.CheckOutTimeUtc is null)
            throw new InvalidOperationException(
                "Refunds are available after check-out (for unused time) or for a cancellation made within 15 minutes of booking.");

        var netPaid = NetPaid(bookingPayments);
        var unused = decimal.Round(netPaid - booking.FinalAmount, 2);

        if (unused <= 0)
            throw new InvalidOperationException("No refund due — your final fare used up the full amount you paid.");

        return Math.Min(payment.Amount, unused);
    }

    /// <summary>Money kept for a booking: paid amounts minus approved / pending refunds.</summary>
    private static decimal NetPaid(IEnumerable<PaymentEntity> payments)
        => payments.Sum(p => p.Status switch
        {
            PaymentStatus.Paid => p.Amount,
            PaymentStatus.RefundRequested => p.Amount - (p.RefundAmount ?? 0),
            PaymentStatus.Refunded => p.Amount - (p.RefundAmount ?? p.Amount),
            _ => 0m
        });

    private static PaymentResponse Map(PaymentEntity payment) => new()
    {
        Id = payment.Id,
        BookingId = payment.BookingId,
        UserId = payment.UserId,
        Amount = payment.Amount,
        Currency = payment.Currency,
        PaymentMethod = payment.PaymentMethod,
        Status = payment.Status,
        TransactionReference = payment.TransactionReference,
        ProviderReference = payment.ProviderReference,
        Notes = payment.Notes,
        PaidAtUtc = payment.PaidAtUtc,
        RefundedAtUtc = payment.RefundedAtUtc,
        RefundAmount = payment.RefundAmount,
        RefundReason = payment.RefundReason,
        RefundRequestedAtUtc = payment.RefundRequestedAtUtc,
        CreatedAtUtc = payment.CreatedAtUtc,
        UpdatedAtUtc = payment.UpdatedAtUtc
    };
}
