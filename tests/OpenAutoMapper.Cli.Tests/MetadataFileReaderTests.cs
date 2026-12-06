using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using OpenAutoMapper.Cli.Scaffold;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

public sealed class MetadataFileReaderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("oam-meta-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void Anything_it_cannot_read_is_a_problem_not_a_skip()
    {
        Write("A.cs", """
            using OpenAutoMapper.Sql;
            [assembly: SqlColumn("dbo", "T", "Id", "int")]
            [assembly: SqlColumn("dbo", "T", Names.Column, "int")]
            [assembly: OpenAutoMapper.Sql.SqlColumnAttribute("dbo", "T", "Flag", "bit", IsNullable = Some.Value)]
            """);

        var read = MetadataFileReader.Read(MetadataFileReader.Files(_directory));

        read.Problems.Should().HaveCount(2);
        read.Problems[0].Should().Contain("A.cs(3)").And.Contain("four string literals");
        read.Problems[1].Should().Contain("IsNullable must be true or false");
    }

    [Fact]
    public void Duplicates_across_files_and_two_metadata_markers_are_found_and_bin_obj_are_ignored()
    {
        Write("A.cs", """[assembly: SqlMetadata] [assembly: SqlColumn("dbo", "T", "Id", "int")]""");
        Write("B.cs", """[assembly: SqlMetadata] [assembly: SqlColumn("DBO", "t", "ID", "bigint")]""");
        Write(Path.Combine("obj", "C.cs"), """[assembly: SqlColumn("dbo", "T", "Id", "int")]""");

        var read = MetadataFileReader.Read(MetadataFileReader.Files(_directory));

        read.Duplicates.Should().ContainSingle().Which.Should().Contain("dbo.T.Id is declared 2 times").And.Contain("A.cs(1)").And.Contain("B.cs(1)");
        read.MetadataMarkers.Should().Be(2);
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
