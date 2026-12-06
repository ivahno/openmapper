// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace Shop.Data;

/// <summary>A row of table [sales].[Order].</summary>
public sealed class Order
{
    public int OrderId { get; set; }

    /// <summary>Column [Display Name]: select it AS DisplayName, as results map to members by name.</summary>
    public string? DisplayName { get; set; }

    /// <summary>Column [Region.Code]: select it AS RegionCode, as results map to members by name.</summary>
    public string RegionCode { get; set; } = "";

    /// <summary>Column [Region Code]: select it AS RegionCode1, as results map to members by name.</summary>
    public string RegionCode1 { get; set; } = "";

    /// <summary>Column [Order]: select it AS Order1, as results map to members by name.</summary>
    public string Order1 { get; set; } = "";

    /// <summary>Column [2ndLine]: select it AS _2ndLine, as results map to members by name.</summary>
    public string? _2ndLine { get; set; }

    public bool Class { get; set; }

    public byte[] RV { get; set; } = global::System.Array.Empty<byte>();

    public decimal? Total { get; set; }

    public global::System.DateOnly? ShippedOn { get; set; }

    public global::System.DateTime At { get; set; }

    public byte[]? Bytes { get; set; }

    /// <summary>Column [Say "hi"]: select it AS SayHi, as results map to members by name.</summary>
    public string? SayHi { get; set; }

    // Column [Payload] (sql_variant) has no supported C# type and was skipped.
}
