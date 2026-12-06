using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace OpenAutoMapper.Projection.Tests;

// A source that has its own `Color` column *and* a navigation whose `Color` is the one the
// destination asks for. Projections must follow the configured navigation path, never fall
// back to the same-named member on the source.

public class Category
{
    public int Id { get; set; }
    public string Color { get; set; } = "";
}

public class Supplier
{
    public int Id { get; set; }
    public DateTime? LockedAt { get; set; }
}

public class Product
{
    public int Id { get; set; }
    public string Color { get; set; } = "";
    public int CategoryId { get; set; }
    public Category Category { get; set; } = null!;
    public int? SupplierId { get; set; }
    public Supplier? Supplier { get; set; }
}

public class ProductDto
{
    public int Id { get; set; }
    public string Color { get; set; } = "";
    public DateTime? SupplierLockedAt { get; set; }
}

public class ProductAttributeDto
{
    public int Id { get; set; }

    [MapFrom("Category.Color")]
    public string Color { get; set; } = "";
}

public sealed class CatalogProjectionProfile : Profile
{
    public CatalogProjectionProfile()
    {
        CreateProjection<Product, ProductDto>()
            .ForMember(d => d.Color, o => o.MapFrom(s => s.Category.Color))
            .ForMember(d => d.SupplierLockedAt, o => o.MapFrom(s => s.Supplier!.LockedAt));

        CreateProjection<Product, ProductAttributeDto>();
    }
}

public sealed class CatalogDbContext : DbContext
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        => optionsBuilder.UseSqlite("Data Source=:memory:");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>().HasOne(p => p.Category).WithMany().HasForeignKey(p => p.CategoryId);
        modelBuilder.Entity<Product>().HasOne(p => p.Supplier).WithMany().HasForeignKey(p => p.SupplierId);
    }
}

public sealed class NavigationMapFromProjectionTests : IDisposable
{
    private static readonly DateTime _lockedAt = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly CatalogDbContext _db;

    public NavigationMapFromProjectionTests()
    {
        _db = new CatalogDbContext();
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();
        _db.Products.Add(new Product
        {
            Color = "own-blue",
            Category = new Category { Color = "category-red" },
            Supplier = new Supplier { LockedAt = _lockedAt },
        });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ForMember_MapFrom_navigation_path_wins_over_same_named_source_member()
    {
        var result = _db.Products.ProjectToProductDto().Single();

        result.Color.Should().Be("category-red");
    }

    [Fact]
    public void ForMember_MapFrom_through_a_null_forgiving_navigation_reads_the_navigation()
    {
        var result = _db.Products.ProjectToProductDto().Single();

        result.SupplierLockedAt.Should().Be(_lockedAt);
    }

    [Fact]
    public void ForMember_MapFrom_navigation_paths_keep_their_joins_in_sql()
    {
        var sql = _db.Products.ProjectToProductDto().ToQueryString();

        sql.Should().Contain("JOIN \"Categories\"").And.Contain("JOIN \"Suppliers\"");
    }

    [Fact]
    public void MapFrom_attribute_with_navigation_path_wins_over_same_named_source_member()
    {
        var result = _db.Products.ProjectToProductAttributeDto().Single();

        result.Color.Should().Be("category-red");
    }

    [Fact]
    public void In_memory_projection_follows_the_navigation_path_too()
    {
        var products = new[]
        {
            new Product { Id = 1, Color = "own-blue", Category = new Category { Color = "category-red" }, Supplier = new Supplier { LockedAt = _lockedAt } },
        };

        var result = products.AsQueryable().ProjectToProductDto().Single();

        result.Color.Should().Be("category-red");
        result.SupplierLockedAt.Should().Be(_lockedAt);
    }
}
