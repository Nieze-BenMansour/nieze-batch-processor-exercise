using Microsoft.EntityFrameworkCore;

namespace BatchProcessor;

public class AppDbContext : DbContext
{
    public DbSet<TransactionRaw> TransactionsRaw { get; set; }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.UseSqlite("Data Source=meridian_transactions.db");
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TransactionRaw>().ToTable("TransactionsRaw");
        modelBuilder.Entity<TransactionRaw>().HasKey(t => t.Id);
    }
}

public class TransactionRaw
{
    public int Id { get; set; }
    public string BatchId { get; set; }
    public DateTime ProcessedAt { get; set; }
    public string Isin { get; set; }
    public string InstrumentName { get; set; }
    public string InstrumentSector { get; set; }
    public string IssuerCountry { get; set; }
    public string CounterpartyName { get; set; }
    public string CounterpartyBic { get; set; }
    public int Quantity { get; set; }
    public double UnitPrice { get; set; }
    public string Currency { get; set; }
    public string FxRateUsed { get; set; }
    public double EurAmount { get; set; }
    public string RawAuditTags { get; set; }
    public string Status { get; set; }
}
