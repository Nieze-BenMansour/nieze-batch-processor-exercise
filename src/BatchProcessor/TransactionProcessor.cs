using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace BatchProcessor;

// Meridian Securities Operations - Morning Batch Processor
// Handles file ingestion, instrument lookup, FX conversion, audit tagging, and database storage.
public class TransactionProcessor
{
    private const string InputFilePath = "data/batch_input.json";
    private const string FxApiBaseUrl = "https://api.frankfurter.dev/v1";
    private const double HighValueThresholdEur = 100_000.0;
    private const double RegulatoryReportingThresholdEur = 10_000.0;
    private const double MaxSingleOrderWarningEur = 500_000.0;

    private readonly Dictionary<string, InstrumentMetadata> _instrumentCatalog = new()
    {
        ["US0378331005"] = new InstrumentMetadata("Apple Inc.", "Technology", "US", "EQUITY"),
        ["FR0000120271"] = new InstrumentMetadata("TotalEnergies SE", "Energy", "FR", "EQUITY"),
        ["DE0007164600"] = new InstrumentMetadata("SAP SE", "Technology", "DE", "EQUITY"),
        ["GB0002374006"] = new InstrumentMetadata("Diageo plc", "Consumer Staples", "GB", "EQUITY"),
        ["CH0012032048"] = new InstrumentMetadata("Roche Holding AG", "Healthcare", "CH", "EQUITY"),
        ["JP3633400001"] = new InstrumentMetadata("Toyota Motor Corp", "Automotive", "JP", "EQUITY"),
        ["NL0000235190"] = new InstrumentMetadata("Airbus SE", "Aerospace", "NL", "EQUITY"),
        ["US5949181045"] = new InstrumentMetadata("Microsoft Corp", "Technology", "US", "EQUITY")
    };

    private readonly Dictionary<string, string> _knownCounterpartyBics = new()
    {
        ["BNP Paribas Securities Services"] = "PARBFRPPXXX",
        ["Deutsche Bank AG"] = "DEUTDEFFXXX",
        ["J.P. Morgan SE"] = "CHASDEFXXXX",
        ["UBS Switzerland AG"] = "UBSWCHZH80A",
        ["Barclays Bank PLC"] = "BARCGB22XXX",
        ["Nomura Holdings Inc."] = "NMRAJPJTXXX",
        ["Societe Generale"] = "SOGEFRPPXXX",
        ["Goldman Sachs Bank Europe SE"] = "GOLDDEFFXXX"
    };

    public void RunMorningBatch()
    {
        var overallStopwatch = Stopwatch.StartNew();
        var batchId = $"BATCH-{DateTime.UtcNow:yyyyMMdd-HHmmss}";

        Console.WriteLine("=================================================================");
        Console.WriteLine("  MERIDIAN SECURITIES OPERATIONS - MORNING BATCH PROCESSOR v1.4  ");
        Console.WriteLine("=================================================================");
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Starting batch run: {batchId}");
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Reading input file: {InputFilePath}");

        if (!File.Exists(InputFilePath))
        {
            Console.WriteLine($"[ERROR] Input file '{InputFilePath}' was not found. Aborting.");
            return;
        }

        string rawJson = File.ReadAllText(InputFilePath);
        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Loaded {rawJson.Length:N0} characters from JSON file.");

        var incomingTransactions = JsonSerializer.Deserialize<List<IncomingTransactionDto>>(
            rawJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        if (incomingTransactions == null)
        {
            Console.WriteLine("[ERROR] Failed to deserialize batch file.");
            return;
        }

        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Parsed {incomingTransactions.Count:N0} rows from batch file.");

        // Clear today's previous morning rows before reloading the latest batch file
        using (var cleanupDb = new AppDbContext())
        {
            Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Clearing today's existing morning rows before reload...");
            var todayUtc = DateTime.UtcNow.Date;

            var todaysExistingRows = cleanupDb.TransactionsRaw
                .ToList()
                .Where(t => t.ProcessedAt.Date == todayUtc)
                .ToList();

            if (todaysExistingRows.Count > 0)
            {
                cleanupDb.TransactionsRaw.RemoveRange(todaysExistingRows);
                cleanupDb.SaveChanges();
                Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Deleted {todaysExistingRows.Count:N0} existing rows for {todayUtc:yyyy-MM-dd}.");
            }
            else
            {
                Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] No existing rows found for {todayUtc:yyyy-MM-dd}.");
            }
        }

        // Batch statistics tracked in local mutable variables
        int processedCount = 0;
        int highValueCount = 0;
        int reportableCount = 0;
        int zeroValuationCount = 0;
        int unknownInstrumentCount = 0;
        int duplicateIsinTodayCount = 0;
        double totalEurVolume = 0.0;
        double totalUsdOriginalVolume = 0.0;
        double totalGbpOriginalVolume = 0.0;
        double totalChfOriginalVolume = 0.0;
        double totalJpyOriginalVolume = 0.0;
        double totalOtherOriginalVolume = 0.0;
        var volumeBySector = new Dictionary<string, double>();
        var volumeByCounterparty = new Dictionary<string, double>();

        Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] Beginning row-by-row processing...");

        using var db = new AppDbContext();

        int rowIndex = 0;
        foreach (var item in incomingTransactions)
        {
            rowIndex++;

            string rawIsin = item.Isin.Trim().ToUpperInvariant();

            // Basic ISIN check
            bool isinLooksOkay = rawIsin.Length > 0;
            if (!isinLooksOkay)
            {
                Console.WriteLine($"[WARN] Row {rowIndex}: Empty ISIN detected, continuing anyway.");
            }

            string currency = item.Currency.Trim().ToUpperInvariant();
            string tradeDate = string.IsNullOrWhiteSpace(item.TradeDate)
                ? DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : item.TradeDate.Trim();

            // Check historical transactions for this ISIN to flag intraday repeats and size anomalies
            var existingIsinHistory = db.TransactionsRaw
                .ToList()
                .Where(x => x.Isin == rawIsin)
                .ToList();

            bool seenEarlierToday = existingIsinHistory.Any(x => x.ProcessedAt.Date == DateTime.UtcNow.Date);
            if (seenEarlierToday)
            {
                duplicateIsinTodayCount++;
            }

            double historicalAvgEur = 0.0;
            if (existingIsinHistory.Count > 0)
            {
                historicalAvgEur = existingIsinHistory.Average(x => x.EurAmount);
            }

            // Instrument enrichment
            string instrumentName;
            string instrumentSector;
            string issuerCountry;
            string assetClass;

            if (_instrumentCatalog.TryGetValue(rawIsin, out var metadata))
            {
                instrumentName = metadata.Name;
                instrumentSector = metadata.Sector;
                issuerCountry = metadata.Country;
                assetClass = metadata.AssetClass;
            }
            else
            {
                unknownInstrumentCount++;
                instrumentName = "UNKNOWN_INSTRUMENT";
                instrumentSector = "UNCLASSIFIED";
                issuerCountry = rawIsin.Length >= 2 ? rawIsin.Substring(0, 2) : "XX";
                assetClass = "OTHER";
            }

            // Counterparty enrichment
            string counterpartyName = string.IsNullOrWhiteSpace(item.Counterparty)
                ? "UNSPECIFIED_COUNTERPARTY"
                : item.Counterparty.Trim();

            string counterpartyBic = item.CounterpartyBic;
            if (string.IsNullOrWhiteSpace(counterpartyBic))
            {
                counterpartyBic = _knownCounterpartyBics.TryGetValue(counterpartyName, out var bic)
                    ? bic
                    : "UNKNOWNBICX";
            }

            // Fetch FX rate for this transaction
            double fxRate = FetchFxRate(currency, tradeDate);

            // Calculate EUR valuation
            double grossOriginalAmount = item.Quantity * item.UnitPrice;
            double eurAmount = Math.Round(grossOriginalAmount * fxRate, 2);

            if (eurAmount == 0.0)
            {
                zeroValuationCount++;
            }

            // Build audit tags string for legacy reporting scripts
            string auditTags = BuildAuditTags(
                isinLooksOkay,
                _instrumentCatalog.ContainsKey(rawIsin),
                currency,
                fxRate,
                eurAmount,
                historicalAvgEur,
                seenEarlierToday,
                assetClass);

            // Determine status string
            string status = DetermineStatus(isinLooksOkay, fxRate, eurAmount);

            // Track currency-level totals
            switch (currency)
            {
                case "USD":
                    totalUsdOriginalVolume += grossOriginalAmount;
                    break;
                case "GBP":
                    totalGbpOriginalVolume += grossOriginalAmount;
                    break;
                case "CHF":
                    totalChfOriginalVolume += grossOriginalAmount;
                    break;
                case "JPY":
                    totalJpyOriginalVolume += grossOriginalAmount;
                    break;
                default:
                    totalOtherOriginalVolume += grossOriginalAmount;
                    break;
            }

            totalEurVolume += eurAmount;

            if (eurAmount >= HighValueThresholdEur)
            {
                highValueCount++;
            }

            if (eurAmount >= RegulatoryReportingThresholdEur)
            {
                reportableCount++;
            }

            if (!volumeBySector.ContainsKey(instrumentSector))
            {
                volumeBySector[instrumentSector] = 0.0;
            }
            volumeBySector[instrumentSector] += eurAmount;

            if (!volumeByCounterparty.ContainsKey(counterpartyName))
            {
                volumeByCounterparty[counterpartyName] = 0.0;
            }
            volumeByCounterparty[counterpartyName] += eurAmount;

            // Map to database entity
            var entity = new TransactionRaw
            {
                BatchId = batchId,
                ProcessedAt = DateTime.UtcNow,
                Isin = rawIsin,
                InstrumentName = instrumentName,
                InstrumentSector = instrumentSector,
                IssuerCountry = issuerCountry,
                CounterpartyName = counterpartyName,
                CounterpartyBic = counterpartyBic,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
                Currency = currency,
                FxRateUsed = fxRate.ToString("F6", CultureInfo.InvariantCulture),
                EurAmount = eurAmount,
                RawAuditTags = auditTags,
                Status = status
            };

            // Persist immediately per team convention
            db.TransactionsRaw.Add(entity);
            db.SaveChanges();

            processedCount++;

            if (rowIndex % 50 == 0)
            {
                Console.WriteLine(
                    $"[{DateTime.UtcNow:HH:mm:ss}] Processed {rowIndex:N0}/{incomingTransactions.Count:N0} rows " +
                    $"(elapsed: {overallStopwatch.Elapsed.TotalSeconds:F1}s, total EUR: {totalEurVolume:N2})");
            }
        }

        overallStopwatch.Stop();

        PrintBatchSummaryReport(
            batchId,
            overallStopwatch.Elapsed,
            processedCount,
            highValueCount,
            reportableCount,
            zeroValuationCount,
            unknownInstrumentCount,
            duplicateIsinTodayCount,
            totalEurVolume,
            totalUsdOriginalVolume,
            totalGbpOriginalVolume,
            totalChfOriginalVolume,
            totalJpyOriginalVolume,
            totalOtherOriginalVolume,
            volumeBySector,
            volumeByCounterparty);
    }

    private double FetchFxRate(string currency, string tradeDate)
    {
        if (currency == "EUR")
        {
            return 1.0;
        }

        double rate = 0.0;

        try
        {
            using var httpClient = new HttpClient();
            httpClient.Timeout = TimeSpan.FromSeconds(5);

            string requestUrl = $"{FxApiBaseUrl}/{tradeDate}?base={currency}&symbols=EUR";
            var response = httpClient.GetAsync(requestUrl).GetAwaiter().GetResult();

            if (response.IsSuccessStatusCode)
            {
                string responseBody = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                using var doc = JsonDocument.Parse(responseBody);

                if (doc.RootElement.TryGetProperty("rates", out var ratesElement) &&
                    ratesElement.TryGetProperty("EUR", out var eurElement))
                {
                    rate = eurElement.GetDouble();
                }
            }
        }
        catch
        {
            // Keep batch running on FX API errors
            rate = 0.0;
        }

        return rate;
    }

    private string BuildAuditTags(
        bool isinLooksOkay,
        bool isKnownInstrument,
        string currency,
        double fxRate,
        double eurAmount,
        double historicalAvgEur,
        bool seenEarlierToday,
        string assetClass)
    {
        var tags = new List<string>();

        if (isinLooksOkay)
        {
            tags.Add("VALID");
        }
        else
        {
            tags.Add("INVALID_ISIN");
        }

        if (!isKnownInstrument)
        {
            tags.Add("UNCATALOGUED_INSTRUMENT");
        }

        if (currency == "EUR")
        {
            tags.Add("DOMESTIC_EUR");
            tags.Add("FX_OK");
        }
        else if (fxRate > 0.0)
        {
            tags.Add("FX_OK");
        }
        else
        {
            tags.Add("FX_MISSING");
        }

        if (eurAmount >= RegulatoryReportingThresholdEur)
        {
            tags.Add("REPORTABLE");
        }

        if (eurAmount >= HighValueThresholdEur)
        {
            tags.Add("HIGH_VALUE");
        }

        if (eurAmount >= MaxSingleOrderWarningEur)
        {
            tags.Add("COMPLIANCE_REVIEW");
        }

        if (historicalAvgEur > 0.0 && eurAmount > historicalAvgEur * 3.0)
        {
            tags.Add("ANOMALY_SIZE");
        }

        if (seenEarlierToday)
        {
            tags.Add("REPEAT_INTRADAY_ISIN");
        }

        tags.Add($"ASSET_{assetClass}");

        return string.Join(",", tags);
    }

    private string DetermineStatus(bool isinLooksOkay, double fxRate, double eurAmount)
    {
        if (!isinLooksOkay)
        {
            return "WARNING_ISIN";
        }

        if (fxRate <= 0.0)
        {
            return "PROCESSED_ZERO_FX";
        }

        if (eurAmount >= MaxSingleOrderWarningEur)
        {
            return "PENDING_COMPLIANCE";
        }

        return "PROCESSED";
    }

    private void PrintBatchSummaryReport(
        string batchId,
        TimeSpan elapsed,
        int processedCount,
        int highValueCount,
        int reportableCount,
        int zeroValuationCount,
        int unknownInstrumentCount,
        int duplicateIsinTodayCount,
        double totalEurVolume,
        double totalUsdOriginalVolume,
        double totalGbpOriginalVolume,
        double totalChfOriginalVolume,
        double totalJpyOriginalVolume,
        double totalOtherOriginalVolume,
        Dictionary<string, double> volumeBySector,
        Dictionary<string, double> volumeByCounterparty)
    {
        Console.WriteLine();
        Console.WriteLine("=================================================================");
        Console.WriteLine($"  BATCH COMPLETE: {batchId}");
        Console.WriteLine("=================================================================");
        Console.WriteLine($"  Elapsed Time             : {elapsed.TotalSeconds:F2} seconds");
        Console.WriteLine($"  Total Rows Processed     : {processedCount:N0}");
        Console.WriteLine($"  Total EUR Volume         : EUR {totalEurVolume:N2}");
        Console.WriteLine($"  High-Value Trades        : {highValueCount:N0}");
        Console.WriteLine($"  Reportable Trades        : {reportableCount:N0}");
        Console.WriteLine($"  Zero-Valuation Trades    : {zeroValuationCount:N0}");
        Console.WriteLine($"  Unknown Instruments      : {unknownInstrumentCount:N0}");
        Console.WriteLine($"  Repeat Intraday ISINs    : {duplicateIsinTodayCount:N0}");
        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine("  Original Currency Volumes:");
        Console.WriteLine($"    USD : {totalUsdOriginalVolume:N2}");
        Console.WriteLine($"    GBP : {totalGbpOriginalVolume:N2}");
        Console.WriteLine($"    CHF : {totalChfOriginalVolume:N2}");
        Console.WriteLine($"    JPY : {totalJpyOriginalVolume:N2}");
        Console.WriteLine($"    OTH : {totalOtherOriginalVolume:N2}");
        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine("  EUR Volume by Sector:");
        foreach (var kvp in volumeBySector.OrderByDescending(x => x.Value))
        {
            Console.WriteLine($"    {kvp.Key,-22} : EUR {kvp.Value,14:N2}");
        }
        Console.WriteLine("-----------------------------------------------------------------");
        Console.WriteLine("  EUR Volume by Counterparty:");
        foreach (var kvp in volumeByCounterparty.OrderByDescending(x => x.Value))
        {
            Console.WriteLine($"    {kvp.Key,-32} : EUR {kvp.Value,14:N2}");
        }
        Console.WriteLine("=================================================================");
    }
}

public class IncomingTransactionDto
{
    public string TransactionRef { get; set; }
    public string Isin { get; set; }
    public int Quantity { get; set; }
    public double UnitPrice { get; set; }
    public string Currency { get; set; }
    public string Counterparty { get; set; }
    public string CounterpartyBic { get; set; }
    public string TradeDate { get; set; }
}

public record InstrumentMetadata(string Name, string Sector, string Country, string AssetClass);
