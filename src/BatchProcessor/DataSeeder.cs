using System.Globalization;
using System.Text.Json;

namespace BatchProcessor;

public static class DataSeeder
{
    private const int HistoricalRowCount = 25_000;
    private const int IncomingBatchRowCount = 5_000;
    private const int DeterministicSeed = 20250315;
    private const string DbFilePath = "meridian_transactions.db";
    private const string BatchInputPath = "data/batch_input.json";

    private static readonly (string Isin, string Name, string Sector, string Country, string Currency, double BasePrice)[] ValidInstruments =
    {
        ("US0378331005", "Apple Inc.", "Technology", "US", "USD", 218.50),
        ("FR0000120271", "TotalEnergies SE", "Energy", "FR", "EUR", 58.20),
        ("DE0007164600", "SAP SE", "Technology", "DE", "EUR", 242.75),
        ("GB0002374006", "Diageo plc", "Consumer Staples", "GB", "GBP", 23.40),
        ("CH0012032048", "Roche Holding AG", "Healthcare", "CH", "CHF", 278.10),
        ("JP3633400001", "Toyota Motor Corp", "Automotive", "JP", "JPY", 2850.00),
        ("NL0000235190", "Airbus SE", "Aerospace", "NL", "EUR", 162.30),
        ("US5949181045", "Microsoft Corp", "Technology", "US", "USD", 392.40)
    };

    private static readonly string[] IrregularIsins =
    {
        "US03783",
        "FR0000120271999",
        "DE00071646$$",
        "123456789012",
        "US0378331009",
        "FR0000120270",
        "DE0007164604"
    };

    private static readonly string[] UncataloguedIsins =
    {
        "LU9900112236",
        "IE8800554419"
    };

    private static readonly (string Name, string Bic)[] Counterparties =
    {
        ("BNP Paribas Securities Services", "PARBFRPPXXX"),
        ("Deutsche Bank AG", "DEUTDEFFXXX"),
        ("J.P. Morgan SE", "CHASDEFXXXX"),
        ("UBS Switzerland AG", "UBSWCHZH80A"),
        ("Barclays Bank PLC", "BARCGB22XXX"),
        ("Nomura Holdings Inc.", "NMRAJPJTXXX"),
        ("Societe Generale", "SOGEFRPPXXX"),
        ("Goldman Sachs Bank Europe SE", "GOLDDEFFXXX")
    };

    private static readonly string[] TradeDates =
    {
        "2025-03-03",
        "2025-03-04",
        "2025-03-05",
        "2025-03-06",
        "2025-03-07",
        "2025-03-08",
        "2025-03-09",
        "2025-03-10",
        "2025-03-11",
        "2025-03-12",
        "2025-03-13",
        "2025-03-14",
        "2025-03-15",
        "2025-03-16"
    };

    private static readonly Dictionary<string, double> HistoricalApproxRates = new()
    {
        ["EUR"] = 1.0,
        ["USD"] = 0.921,
        ["GBP"] = 1.192,
        ["CHF"] = 1.048,
        ["JPY"] = 0.00623
    };

    public static void EnsureSeeded()
    {
        if (!File.Exists(BatchInputPath))
        {
            Console.WriteLine($"[Seeder] Generating {IncomingBatchRowCount:N0} deterministic batch input rows at '{BatchInputPath}'...");
            GenerateBatchInputFile(BatchInputPath);
        }

        if (!File.Exists(DbFilePath))
        {
            Console.WriteLine($"[Seeder] Database '{DbFilePath}' not found. Creating and seeding {HistoricalRowCount:N0} historical rows...");
            SeedDatabase();
            Console.WriteLine("[Seeder] Historical database seeding complete.");
        }
    }

    private static void SeedDatabase()
    {
        using var db = new AppDbContext();
        db.Database.EnsureCreated();

        var rng = new Random(DeterministicSeed);
        var baseDate = DateTime.UtcNow.Date.AddDays(-60);

        db.ChangeTracker.AutoDetectChangesEnabled = false;

        const int chunkSize = 5_000;
        var buffer = new List<TransactionRaw>(chunkSize);

        for (int i = 0; i < HistoricalRowCount; i++)
        {
            var inst = ValidInstruments[rng.Next(ValidInstruments.Length)];
            var cp = Counterparties[rng.Next(Counterparties.Length)];
            var qty = rng.Next(10, 2500);
            var price = Math.Round(inst.BasePrice * (0.92 + rng.NextDouble() * 0.16), 2);
            var rate = HistoricalApproxRates[inst.Currency];
            var eurAmount = Math.Round(qty * price * rate, 2);

            // Include an earlier morning run for today
            var processedAt = i >= HistoricalRowCount - 250
                ? DateTime.UtcNow.Date.AddHours(6).AddMinutes(rng.Next(0, 45))
                : baseDate.AddDays(rng.Next(0, 59)).AddHours(rng.Next(7, 18)).AddMinutes(rng.Next(0, 60));

            var batchId = $"BATCH-{processedAt:yyyyMMdd}-AM";

            buffer.Add(new TransactionRaw
            {
                BatchId = batchId,
                ProcessedAt = processedAt,
                Isin = inst.Isin,
                InstrumentName = inst.Name,
                InstrumentSector = inst.Sector,
                IssuerCountry = inst.Country,
                CounterpartyName = cp.Name,
                CounterpartyBic = cp.Bic,
                Quantity = qty,
                UnitPrice = price,
                Currency = inst.Currency,
                FxRateUsed = rate.ToString("F6", CultureInfo.InvariantCulture),
                EurAmount = eurAmount,
                RawAuditTags = eurAmount > 100_000 ? "VALID,FX_OK,HIGH_VALUE,REPORTABLE" : "VALID,FX_OK,REPORTABLE",
                Status = "PROCESSED"
            });

            if (buffer.Count >= chunkSize)
            {
                db.TransactionsRaw.AddRange(buffer);
                db.SaveChanges();
                db.ChangeTracker.Clear();
                buffer.Clear();
            }
        }

        if (buffer.Count > 0)
        {
            db.TransactionsRaw.AddRange(buffer);
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }
    }

    public static void GenerateBatchInputFile(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var rng = new Random(DeterministicSeed + 1);
        var records = new List<object>(IncomingBatchRowCount);

        for (int i = 0; i < IncomingBatchRowCount; i++)
        {
            if (i == 1498 || i == 3199)
            {
                records.Add(null);
                continue;
            }

            var inst = ValidInstruments[rng.Next(ValidInstruments.Length)];
            var cp = Counterparties[rng.Next(Counterparties.Length)];
            var tradeDate = TradeDates[rng.Next(TradeDates.Length)];
            var qty = rng.Next(5, 3000);
            var price = Math.Round(inst.BasePrice * (0.90 + rng.NextDouble() * 0.20), 2);
            var isin = inst.Isin;
            var currency = inst.Currency;

            if (i == 1502 || i == 2750)
            {
                isin = null;
            }
            else if (i == 1510 || i == 4100)
            {
                currency = null;
            }
            else if (i % 37 == 5)
            {
                isin = IrregularIsins[rng.Next(IrregularIsins.Length)];
            }
            else if (i % 67 == 11)
            {
                isin = UncataloguedIsins[rng.Next(UncataloguedIsins.Length)];
            }

            if (currency != null && i % 53 == 7)
            {
                currency = "XYZ";
            }

            records.Add(new
            {
                TransactionRef = $"TXN-20250317-{i + 1:D5}",
                Isin = isin,
                Quantity = qty,
                UnitPrice = price,
                Currency = currency,
                Counterparty = cp.Name,
                CounterpartyBic = cp.Bic,
                TradeDate = tradeDate
            });
        }

        var json = JsonSerializer.Serialize(records, new JsonSerializerOptions
        {
            WriteIndented = false
        });

        File.WriteAllText(outputPath, json);
    }
}
