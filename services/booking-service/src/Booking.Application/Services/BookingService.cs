using Booking.Application.DTOs.Requests;
using Booking.Application.DTOs.Responses;
using Booking.Application.Interfaces;
using Booking.Application.Mappings;
using Booking.Application.Validators;
using Booking.Domain.Enums;
using BookingEntity = Booking.Domain.Entities.Booking;

namespace Booking.Application.Services;

public class BookingService : IBookingService
{
    private readonly IBookingRepository _bookingRepository;
    private readonly ISpotClient _spotClient;
    private readonly IParkingLotClient _parkingLotClient;

    public BookingService(
        IBookingRepository bookingRepository,
        ISpotClient spotClient,
        IParkingLotClient parkingLotClient,
        IPaymentClient paymentClient)
    {
        _bookingRepository = bookingRepository;
        _spotClient = spotClient;
        _parkingLotClient = parkingLotClient;
        _paymentClient = paymentClient;
    }

    private readonly IPaymentClient _paymentClient;

    private static string VehicleLabel(int type) => type switch
    {
        1 => "2-wheelers",
        2 => "4-wheelers",
        3 => "heavy vehicles",
        _ => "other vehicles"
    };

    private const string PaymentUnavailable =
        "Could not verify your payment right now. Please try again in a minute.";

    public async Task<BookingResponse> CreateAsync(CreateBookingRequest request)
    {
        var errors = CreateBookingValidator.Validate(request);

        if (errors.Count > 0)
            throw new Exception(string.Join(" | ", errors));

        var hasOverlap = await _bookingRepository.HasOverlappingBookingAsync(
            request.SpotId,
            request.StartTimeUtc,
            request.EndTimeUtc);

        if (hasOverlap)
            throw new Exception("Spot already booked for selected time.");

        var spot = await _spotClient.GetSpotByIdAsync(request.SpotId);

        // A vehicle may only use a spot built for its type (e.g. a car can't take a bike spot).
        if (request.VehicleType is > 0 && spot is not null && spot.VehicleType > 0 &&
            spot.VehicleType != request.VehicleType)
        {
            throw new Exception(
                $"Spot {spot.SpotNumber} is only for {VehicleLabel(spot.VehicleType)}. " +
                $"Please choose a spot for {VehicleLabel(request.VehicleType.Value)}.");
        }

        var reserved = await _spotClient.ReserveSpotAsync(request.SpotId);

        if (!reserved)
            throw new Exception("Unable to reserve selected spot.");

        var estimatedAmount = request.EstimatedAmount > 0
            ? request.EstimatedAmount
            : CalculateEstimatedAmount(
                request.StartTimeUtc,
                request.EndTimeUtc,
                spot?.PricePerHour ?? 0);

        var lotUpdated = await _parkingLotClient.DecrementAvailableAsync(request.LotId);

        if (!lotUpdated)
        {
            await _spotClient.ReleaseSpotAsync(request.SpotId);
            throw new Exception("Unable to update parking lot availability.");
        }

        var booking = new BookingEntity
        {
            UserId = request.UserId,
            LotId = request.LotId,
            SpotId = request.SpotId,
            VehicleId = request.VehicleId,
            VehiclePlate = request.VehiclePlate,
            BookingType = request.BookingType,
            Status = BookingStatus.Confirmed,
            PaymentState = PaymentState.NotRequired,
            StartTimeUtc = request.StartTimeUtc,
            EndTimeUtc = request.EndTimeUtc,
            EstimatedAmount = estimatedAmount,
            FinalAmount = 0,
            Notes = request.Notes,
            CreatedAtUtc = DateTime.UtcNow
        };

        await _bookingRepository.AddAsync(booking);
        await _bookingRepository.SaveChangesAsync();

        return BookingMappingProfile.ToResponse(booking);
    }

    public async Task<BookingResponse?> GetByIdAsync(int id)
    {
        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return null;

        return BookingMappingProfile.ToResponse(booking);
    }

    public async Task<List<BookingResponse>> GetByUserIdAsync(int userId)
    {
        var items = await _bookingRepository.GetByUserIdAsync(userId);

        return items
            .Select(BookingMappingProfile.ToResponse)
            .ToList();
    }

    public async Task<List<BookingResponse>> GetByLotIdAsync(int lotId)
    {
        var items = await _bookingRepository.GetByLotIdAsync(lotId);

        return items
            .Select(BookingMappingProfile.ToResponse)
            .ToList();
    }

    public async Task<List<BookingResponse>> GetAllAsync()
    {
        var items = await _bookingRepository.GetAllAsync();

        return items
            .Select(BookingMappingProfile.ToResponse)
            .ToList();
    }

    public async Task<bool> CancelAsync(int id, CancelBookingRequest request)
    {
        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return false;

        if (booking.Status == BookingStatus.Cancelled ||
            booking.Status == BookingStatus.Completed)
            return false;

        booking.Status = BookingStatus.Cancelled;
        booking.UpdatedAtUtc = DateTime.UtcNow;
        booking.Notes = request.Reason;

        await _spotClient.ReleaseSpotAsync(booking.SpotId);
        await _parkingLotClient.IncrementAvailableAsync(booking.LotId);

        _bookingRepository.Update(booking);
        await _bookingRepository.SaveChangesAsync();

        return true;
    }

    public async Task<bool> CheckInAsync(int id)
    {
        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return false;

        if (booking.Status != BookingStatus.Confirmed)
            return false;

        // "Pay later" pre-bookings must be paid before the driver can check in.
        if (booking.BookingType == BookingType.PreBooking && booking.EstimatedAmount > 0)
        {
            var paid = await _paymentClient.GetNetPaidAsync(booking.Id)
                ?? throw new Exception(PaymentUnavailable);

            if (paid + 0.01m < booking.EstimatedAmount)
                throw new Exception(
                    $"Payment pending: please pay Rs. {booking.EstimatedAmount - paid:0.##} before check-in.");

            booking.PaymentState = PaymentState.Paid;
        }

        var occupied = await _spotClient.OccupySpotAsync(booking.SpotId);

        if (!occupied)
            return false;

        booking.Status = BookingStatus.Active;
        booking.CheckInTimeUtc = DateTime.UtcNow;
        booking.UpdatedAtUtc = DateTime.UtcNow;

        _bookingRepository.Update(booking);
        await _bookingRepository.SaveChangesAsync();

        return true;
    }

    public async Task<bool> CheckOutAsync(int id, CheckOutRequest request)
    {
        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return false;

        if (booking.Status != BookingStatus.Active)
            return false;

        var checkOutUtc = DateTime.UtcNow;

        if (booking.EstimatedAmount <= 0)
        {
            var spot = await _spotClient.GetSpotByIdAsync(booking.SpotId);
            booking.EstimatedAmount = CalculateEstimatedAmount(
                booking.StartTimeUtc,
                booking.EndTimeUtc,
                spot?.PricePerHour ?? 0);
        }

        var finalAmount = request.FinalAmount > 0
            ? request.FinalAmount
            : CalculateFinalAmount(booking, checkOutUtc);

        // Prepaid bookings: if the driver stayed longer than paid for, collect the extra first.
        // (If they left early, the unused amount can be requested back as a refund.)
        if (booking.BookingType == BookingType.PreBooking && finalAmount > 0)
        {
            var paid = await _paymentClient.GetNetPaidAsync(booking.Id)
                ?? throw new Exception(PaymentUnavailable);

            if (paid + 0.01m < finalAmount)
                throw new Exception(
                    $"Extra time used: please pay the remaining Rs. {finalAmount - paid:0.##} before check-out.");

            booking.PaymentState = PaymentState.Paid;
        }

        booking.Status = BookingStatus.Completed;
        booking.CheckOutTimeUtc = checkOutUtc;
        booking.FinalAmount = finalAmount;
        booking.UpdatedAtUtc = DateTime.UtcNow;

        await _spotClient.ReleaseSpotAsync(booking.SpotId);
        await _parkingLotClient.IncrementAvailableAsync(booking.LotId);

        _bookingRepository.Update(booking);
        await _bookingRepository.SaveChangesAsync();

        return true;
    }

    public async Task<bool> ExtendAsync(int id, ExtendBookingRequest request)
    {
        var errors = ExtendBookingValidator.Validate(request);

        if (errors.Count > 0)
            throw new Exception(string.Join(" | ", errors));

        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return false;

        if (booking.Status != BookingStatus.Confirmed &&
            booking.Status != BookingStatus.Active)
            return false;

        if (request.NewEndTimeUtc <= booking.EndTimeUtc)
            return false;

        booking.EndTimeUtc = request.NewEndTimeUtc;
        booking.UpdatedAtUtc = DateTime.UtcNow;

        _bookingRepository.Update(booking);
        await _bookingRepository.SaveChangesAsync();

        return true;
    }

    public async Task<FarePreviewResponse?> GetFarePreviewAsync(int id)
    {
        var booking = await _bookingRepository.GetByIdAsync(id);

        if (booking is null)
            return null;

        var start = booking.CheckInTimeUtc ?? booking.StartTimeUtc;
        var end = booking.CheckOutTimeUtc ?? DateTime.UtcNow;

        if (end < start)
            end = start;

        if (booking.EstimatedAmount <= 0)
        {
            var spot = await _spotClient.GetSpotByIdAsync(booking.SpotId);
            booking.EstimatedAmount = CalculateEstimatedAmount(
                booking.StartTimeUtc,
                booking.EndTimeUtc,
                spot?.PricePerHour ?? 0);
        }

        var finalAmount = booking.Status == BookingStatus.Completed && booking.FinalAmount > 0
            ? decimal.Round(booking.FinalAmount, 2)
            : decimal.Round(CalculateFinalAmount(booking, end), 2);

        var paid = await _paymentClient.GetNetPaidAsync(booking.Id);
        var paidValue = paid ?? 0m;

        // Before check-in the driver owes the booked estimate; after check-in, the running fare.
        var owed = booking.Status == BookingStatus.Confirmed ? booking.EstimatedAmount : finalAmount;

        return new FarePreviewResponse
        {
            BookingId = booking.Id,
            EstimatedAmount = booking.EstimatedAmount,
            FinalAmount = finalAmount,
            PaidAmount = paid,
            AmountDue = Math.Max(0m, decimal.Round(owed - paidValue, 2)),
            RefundDue = booking.Status == BookingStatus.Completed
                ? Math.Max(0m, decimal.Round(paidValue - finalAmount, 2))
                : 0m
        };
    }

    private static decimal CalculateEstimatedAmount(
        DateTime startUtc,
        DateTime endUtc,
        decimal pricePerHour)
    {
        if (pricePerHour <= 0)
            return 0;

        var bookedHours = Math.Ceiling((endUtc - startUtc).TotalHours);
        if (bookedHours < 1)
            bookedHours = 1;

        return decimal.Round(pricePerHour * (decimal)bookedHours, 2);
    }

    private static decimal CalculateFinalAmount(BookingEntity booking, DateTime endUtc)
    {
        var startUtc = booking.CheckInTimeUtc ?? booking.StartTimeUtc;
        if (endUtc < startUtc)
            endUtc = startUtc;

        var bookedHours = Math.Ceiling((booking.EndTimeUtc - booking.StartTimeUtc).TotalHours);
        if (bookedHours < 1)
            bookedHours = 1;

        var hourlyRate = booking.EstimatedAmount > 0
            ? booking.EstimatedAmount / (decimal)bookedHours
            : 0;

        // Billed in half-hour steps: up to 30 min = half the hourly rate,
        // 31-60 min = full rate, 61-90 min = 1.5x, and so on.
        var parkedMinutes = (endUtc - startUtc).TotalMinutes;
        var halfHours = Math.Ceiling(parkedMinutes / 30);
        if (halfHours < 1)
            halfHours = 1;

        return decimal.Round(hourlyRate * (decimal)halfHours / 2, 2);
    }

    public async Task<LastParkedResponse?> GetLastParkedAsync(int userId)
    {
        var bookings = await _bookingRepository.GetByUserIdAsync(userId);

        var booking = bookings
            .Where(x => x.CheckInTimeUtc.HasValue)
            .OrderByDescending(x => x.CheckInTimeUtc)
            .ThenByDescending(x => x.CreatedAtUtc)
            .FirstOrDefault();

        if (booking is null)
            return null;

        var lot = await _parkingLotClient.GetParkingLotByIdAsync(booking.LotId);
        var spot = await _spotClient.GetSpotByIdAsync(booking.SpotId);

        return new LastParkedResponse
        {
            BookingId = booking.Id,
            LotId = booking.LotId,
            SpotId = booking.SpotId,
            LotName = lot?.Name ?? $"Lot {booking.LotId}",
            Floor = spot?.Floor.ToString() ?? string.Empty,
            Section = null,
            SpotNumber = spot?.SpotNumber ?? booking.SpotId.ToString(),
            ParkedAtUtc = booking.CheckInTimeUtc!.Value,
            Note = string.IsNullOrWhiteSpace(booking.Notes) ? null : booking.Notes,
            PhotoUrl = null
        };
    }
}
