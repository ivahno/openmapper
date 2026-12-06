// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace Shop.Data;

// Column [Payload] (sql_variant) has no supported C# type and was skipped.
/// <summary>A row of table [sales].[Order].</summary>
/// <param name="DisplayName">Column [Display Name]: select it AS DisplayName, as results map to members by name.</param>
/// <param name="RegionCode">Column [Region.Code]: select it AS RegionCode, as results map to members by name.</param>
/// <param name="RegionCode1">Column [Region Code]: select it AS RegionCode1, as results map to members by name.</param>
/// <param name="Order1">Column [Order]: select it AS Order1, as results map to members by name.</param>
/// <param name="_2ndLine">Column [2ndLine]: select it AS _2ndLine, as results map to members by name.</param>
/// <param name="SayHi">Column [Say "hi"]: select it AS SayHi, as results map to members by name.</param>
public sealed record Order(int OrderId, string DisplayName, string RegionCode, string RegionCode1, string Order1, string _2ndLine, bool Class, byte[] RV, decimal? Total, global::System.DateOnly? ShippedOn, global::System.DateTime At, byte[] Bytes, string SayHi);
