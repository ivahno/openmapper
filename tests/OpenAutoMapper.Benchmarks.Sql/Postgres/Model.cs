using System;

namespace OpenAutoMapper.Benchmarks.Sql.Postgres;

/// <summary>A row of bench.item, as OpenAutoMapper.Sql and ADO.NET read it.</summary>
public sealed record ItemRow(long ItemId, string Sku, string? Name, decimal Price, int Quantity, DateTimeOffset CreatedAt, DateOnly? ShippedOn, bool IsActive);

/// <summary>A join projection: an item's SKU with one of its notes.</summary>
public sealed record ItemNote(string Sku, string Body, DateTimeOffset CreatedAt);

/// <summary>bench.item as an EF Core entity.</summary>
public sealed class ItemEntity
{
    public long ItemId { get; set; }

    public string Sku { get; set; } = "";

    public string? Name { get; set; }

    public decimal Price { get; set; }

    public int Quantity { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateOnly? ShippedOn { get; set; }

    public bool IsActive { get; set; }

    /// <summary>xmin, the concurrency token.</summary>
    public uint Version { get; set; }
}

/// <summary>bench.note as an EF Core entity.</summary>
public sealed class NoteEntity
{
    public long NoteId { get; set; }

    public long ItemId { get; set; }

    public ItemEntity Item { get; set; } = null!;

    public string Body { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}
