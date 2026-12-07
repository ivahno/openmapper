using Microsoft.EntityFrameworkCore;

namespace OpenAutoMapper.Benchmarks.Sql.Postgres;

public sealed class BenchContext(DbContextOptions<BenchContext> options) : DbContext(options)
{
    public DbSet<ItemEntity> Items => Set<ItemEntity>();

    public DbSet<NoteEntity> Notes => Set<NoteEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("bench");
        modelBuilder.Entity<ItemEntity>(item =>
        {
            item.ToTable("item");
            item.HasKey(i => i.ItemId);
            item.Property(i => i.ItemId).HasColumnName("item_id");
            item.Property(i => i.Sku).HasColumnName("sku");
            item.Property(i => i.Name).HasColumnName("name");
            item.Property(i => i.Price).HasColumnName("price");
            item.Property(i => i.Quantity).HasColumnName("quantity");
            item.Property(i => i.CreatedAt).HasColumnName("created_at");
            item.Property(i => i.ShippedOn).HasColumnName("shipped_on");
            item.Property(i => i.IsActive).HasColumnName("is_active");
            item.Property(i => i.Version).HasColumnName("xmin").HasColumnType("xid").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken();
        });
        modelBuilder.Entity<NoteEntity>(note =>
        {
            note.ToTable("note");
            note.HasKey(n => n.NoteId);
            note.Property(n => n.NoteId).HasColumnName("note_id");
            note.Property(n => n.ItemId).HasColumnName("item_id");
            note.Property(n => n.Body).HasColumnName("body");
            note.Property(n => n.CreatedAt).HasColumnName("created_at");
            note.HasOne(n => n.Item).WithMany().HasForeignKey(n => n.ItemId);
        });
    }
}
