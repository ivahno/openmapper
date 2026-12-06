// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of table [dbo].[Shipment].</summary>
public sealed record Shipment(string ShipmentNo, int ItemId, int Quantity, byte[] RV, int? QuantityTwice);
