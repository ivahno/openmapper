using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.Tests;

/// <summary>The JSON a list parameter is sent as (1.4.0 S5).</summary>
public sealed class SqlJsonTests
{
    private static readonly string[] _text = ["é中 \"q\""];

    [Fact]
    public void Values_are_written_with_invariant_culture_and_ISO_dates()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        try
        {
            SqlJson.Array(new[] { 1.5m, -2m, 79228162514264337593543950335m }, static (w, v) => w.WriteNumberValue(v), "p").Should().Be("[1.5,-2,79228162514264337593543950335]");
            var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
            SqlJson.Array(new[] { at }, static (w, v) => SqlJson.WriteDateTime(w, v, false), "p").Should().Be("[\"2026-01-02T03:04:05.1234567\"]", "the stored value, without its Kind");
            SqlJson.Array(new[] { at }, static (w, v) => SqlJson.WriteDateTime(w, v, true), "p").Should().Be("[\"2026-01-02T03:04:05.123\"]");
            SqlJson.Array(new[] { new DateOnly(2026, 12, 31) }, static (w, v) => SqlJson.WriteDateOnly(w, v), "p").Should().Be("[\"2026-12-31\"]");
            SqlJson.Array(new[] { Guid.Parse("a3f1c8de-0000-4000-8000-000000000001") }, static (w, v) => w.WriteStringValue(v), "p").Should().Be("[\"a3f1c8de-0000-4000-8000-000000000001\"]");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Strings_round_trip_through_a_JSON_reader()
    {
        var values = new[] { "O'Brien \\ \"q\"", "é中" + (char)0x2028, "", null };
        var json = SqlJson.Array(values, static (w, v) => w.WriteStringValue(v), "p");
        using var document = JsonDocument.Parse(json);
        var read = new List<string?>();
        foreach (var e in document.RootElement.EnumerateArray())
        {
            read.Add(e.ValueKind == JsonValueKind.Null ? null : e.GetString());
        }

        read.Should().Equal(values);
    }

    [Fact]
    public void A_timestamptz_value_must_be_UTC_and_text_isnt_escaped_beyond_JSON()
    {
        SqlJson.Array(new[] { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) }, static (w, v) => SqlJson.WriteDateTimeUtc(w, v), "p").Should().Be("[\"2026-01-02T03:04:05.0000000Z\"]");
        Assert.Throws<ArgumentException>(() => SqlJson.Array(new[] { new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local) }, static (w, v) => SqlJson.WriteDateTimeUtc(w, v), "p"));
        Assert.Throws<ArgumentException>(() => SqlJson.Array(new[] { new DateTime(2026, 1, 2) }, static (w, v) => SqlJson.WriteDateTimeUtc(w, v), "p"));
        SqlJson.Array(_text, static (w, v) => w.WriteStringValue(v), "p").Should().Be("[\"é中 \\\"q\\\"\"]");
    }

    [Fact]
    public void An_empty_list_is_an_empty_array_and_null_is_an_ArgumentNullException_naming_the_parameter()
    {
        SqlJson.Array(Array.Empty<int>(), static (w, v) => w.WriteNumberValue(v), "ids").Should().Be("[]");
        SqlJson.Array(new List<int>(), static (w, v) => w.WriteNumberValue(v), "ids").Should().Be("[]");
        SqlJson.Array(System.Linq.Enumerable.Empty<int>(), static (w, v) => w.WriteNumberValue(v), "ids").Should().Be("[]");
        Assert.Throws<ArgumentNullException>(() => SqlJson.Array<int>(null!, static (w, v) => w.WriteNumberValue(v), "ids")).ParamName.Should().Be("ids");
        SqlJson.NullRow("rows").ParamName.Should().Be("rows");
    }

    [Fact]
    public void List_fast_path_and_large_payload_growing_pooled_buffer_round_trip()
    {
        var list = new List<string>(5_000);
        for (var i = 0; i < 5_000; i++)
        {
            list.Add($"item-{i:D5}-é\"\\");
        }

        var json = SqlJson.Array(list, static (w, v) => w.WriteStringValue(v), "items");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetArrayLength().Should().Be(5_000);
        doc.RootElement[0].GetString().Should().Be("item-00000-é\"\\");
        doc.RootElement[4999].GetString().Should().Be("item-04999-é\"\\");
    }

    [Fact]
    public void SQL_Server_sends_it_as_one_nvarchar_max()
    {
        var parameter = SqlServerParameters.Json("@skus", "[\"a\"]");
        parameter.SqlDbType.Should().Be(System.Data.SqlDbType.NVarChar);
        parameter.Size.Should().Be(-1);
        parameter.Value.Should().Be("[\"a\"]");
    }
}
