using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using OpenAutoMapper.OData;

namespace Shop.Catalog;

/// <summary>A positional record: built through its constructor. Its lines join on OrderLineDto.ProductId (by convention).</summary>
[ODataEntity]
public sealed partial record ProductDto(int Id, string Name, decimal Price, Shop.ViewModels.OrderStatus? LastStatus)
{
    public string Unit { get; init; } = "pcs";

    /// <summary>The foreign key of <see cref="Supplier.Products"/> (by convention).</summary>
    public int? SupplierId { get; init; }

    public IReadOnlyList<Shop.ViewModels.OrderLineDto> Lines { get; init; } = Array.Empty<Shop.ViewModels.OrderLineDto>();
}

/// <summary>Every supported kind, once non-nullable and once nullable; nested in a partial class.</summary>
#pragma warning disable CA1720 // Members named after their kinds, on purpose.
public static partial class Kinds
{
    [ODataEntity]
    public sealed partial class AllKinds
    {
        [Key] public Guid Key { get; set; }
        public bool Boolean { get; set; }
        public byte Byte { get; set; }
        public short Int16 { get; set; }
        public int Int32 { get; set; }
        public long Int64 { get; set; }
        public float Single { get; set; }
        public double Double { get; set; }
        public decimal Decimal { get; set; }
        public string String { get; set; } = "";
        public Guid Guid { get; set; }
        public DateTimeOffset DateTimeOffset { get; set; }
        public DateTime DateTime { get; set; }
        public DateOnly DateOnly { get; set; }
        public TimeOnly TimeOnly { get; set; }
        public bool? NBoolean { get; set; }
        public byte? NByte { get; set; }
        public short? NInt16 { get; set; }
        public int? NInt32 { get; set; }
        public long? NInt64 { get; set; }
        public float? NSingle { get; set; }
        public double? NDouble { get; set; }
        public decimal? NDecimal { get; set; }
        public string? NString { get; set; }
        public Guid? NGuid { get; set; }
        public DateTimeOffset? NDateTimeOffset { get; set; }
        public DateTime? NDateTime { get; set; }
        public DateOnly? NDateOnly { get; set; }
        public TimeOnly? NTimeOnly { get; set; }
    }
}
#pragma warning restore CA1720

/// <summary>Required members, one of them a navigation; and two names that differ only by case.</summary>
[ODataEntity]
public sealed partial class Supplier
{
    public required int Id { get; init; }

    public required string Name { get; init; }

    [JsonPropertyName("name")]
    public string? LowerName { get; set; }

    public required List<ProductDto> Products { get; init; }

    [JsonIgnore]
    public string Ignored { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string Kept { get; set; } = "kept";
}
