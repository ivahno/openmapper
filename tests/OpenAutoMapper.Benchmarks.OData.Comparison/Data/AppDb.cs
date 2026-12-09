using System.Text;
using Microsoft.EntityFrameworkCore;

namespace OpenAutoMapper.Benchmarks.OData.Comparison.Data;

// The EF Core model of the sample's PostgreSQL schema (eng/odata-harness/db/postgres/init.sql),
// as a developer would write it: entities with navigations, tables and columns in snake_case. Read-only, no tracking.
// Tenant rule, the documented EF Core way: global query filters on orders and lines read the context's TenantId, which
// the controller sets per request (also inside navigations: an order's lines, a customer's orders).
public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    /// <summary>The request's tenant (set by the controller before any query; the context is pooled).</summary>
    public int TenantId { get; set; }

    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>().ToTable("orders");
        modelBuilder.Entity<OrderLine>().ToTable("order_lines");
        modelBuilder.Entity<Customer>().ToTable("customers");
        modelBuilder.Entity<Product>().ToTable("products");

        modelBuilder.Entity<Order>().HasOne(o => o.Customer).WithMany(c => c.Orders).HasForeignKey(o => o.CustomerId);
        modelBuilder.Entity<OrderLine>().HasOne(l => l.Order).WithMany(o => o.Lines).HasForeignKey(l => l.OrderId);
        modelBuilder.Entity<OrderLine>().HasOne(l => l.CatalogProduct).WithMany().HasForeignKey(l => l.ProductId);
        modelBuilder.Entity<Product>().Property(p => p.Id).ValueGeneratedNever();
        modelBuilder.Entity<Customer>().Property(c => c.Id).ValueGeneratedNever();
        modelBuilder.Entity<Order>().Property(o => o.Id).ValueGeneratedNever();
        modelBuilder.Entity<OrderLine>().Property(l => l.Id).ValueGeneratedNever();
        modelBuilder.Entity<Order>().Property(o => o.ShippedAt).HasColumnType("timestamp without time zone");
        modelBuilder.Entity<Order>().Property(o => o.Priority).HasConversion<short>();   // an int-backed enum in a smallint column
        modelBuilder.Entity<Order>().HasQueryFilter(o => o.TenantId == TenantId);
        modelBuilder.Entity<OrderLine>().HasQueryFilter(l => l.TenantId == TenantId);

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(SnakeCase(property.Name));
            }
        }
    }

    private static string SnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                sb.Append('_');
            }

            sb.Append(char.ToLowerInvariant(name[i]));
        }

        return sb.ToString();
    }
}

public sealed class Order
{
    public int Id { get; set; }
    public int TenantId { get; set; }
    public string Number { get; set; } = "";
    public decimal Total { get; set; }
    public OrderStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Note { get; set; }
    public int CustomerId { get; set; }
    public OrderTags Tags { get; set; }
    public DateOnly DueDate { get; set; }
    public TimeOnly? DeliveryTime { get; set; }
    public DateTime? ShippedAt { get; set; }
    public bool? IsGift { get; set; }
    public double? Weight { get; set; }
    public float? Rating { get; set; }
    public Guid ExternalId { get; set; }
    public byte Channel { get; set; }
    public OrderPriority Priority { get; set; }

    public Customer Customer { get; set; } = null!;
    public List<OrderLine> Lines { get; set; } = [];
}

public sealed class OrderLine
{
    public int Id { get; set; }
    public int TenantId { get; set; }
    public int OrderId { get; set; }
    public string Product { get; set; } = "";
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public long ProductId { get; set; }
    public byte Discount { get; set; }

    public Order Order { get; set; } = null!;
    public Product CatalogProduct { get; set; } = null!;
}

public sealed class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Country { get; set; }

    public List<Order> Orders { get; set; } = [];
}

public sealed class Product
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string? Category { get; set; }
    public decimal ListPrice { get; set; }
}
