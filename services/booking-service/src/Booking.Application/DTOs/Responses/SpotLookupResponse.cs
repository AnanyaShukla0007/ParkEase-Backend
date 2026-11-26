namespace Booking.Application.DTOs.Responses;

public class SpotLookupResponse
{
    public int SpotId { get; set; }
    public int LotId { get; set; }
    public string SpotNumber { get; set; } = string.Empty;
    public int Floor { get; set; }
    public decimal PricePerHour { get; set; }

    /// <summary>1 = 2-wheeler, 2 = 4-wheeler, 3 = heavy</summary>
    public int VehicleType { get; set; }
}
