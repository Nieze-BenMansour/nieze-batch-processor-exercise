# Meridian Securities Operations - Morning Batch Processor

Internal .NET 10 console application responsible for ingesting the daily securities transaction batch, enriching instrument and counterparty details, converting trade amounts to EUR, and persisting results to the local SQLite reporting store.

## Overview

- **Input:** `data/batch_input.json` (daily multi-currency securities transactions)
- **FX Rates:** Live EUR conversion via the Frankfurter FX API (`https://api.frankfurter.dev/v1/{yyyy-MM-dd}?base={currency}&symbols=EUR`). A static reference file is available in `data/fallback_rates.json` for offline development.
- **Storage:** Local SQLite database (`meridian_transactions.db`), initialized automatically on first run by `DataSeeder` with historical reference data.

## Repository Layout

```text
├── SecuritiesBatchProcessor.sln
├── AGENTS.md                        # Legacy team engineering guidelines
├── data/
│   ├── batch_input.json             # Incoming morning batch file
│   └── fallback_rates.json          # Static ECB reference rates
├── src/
│   └── BatchProcessor/              # Console batch processor (EF Core + SQLite)
└── tests/
    └── BatchProcessor.Tests/        # xUnit test suite
```

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

## Build, Test & Run

```bash
# Restore NuGet packages
dotnet restore

# Build the solution
dotnet build

# Run tests
dotnet test

# Run the morning batch processor (auto-seeds SQLite DB on first run)
dotnet run --project src/BatchProcessor
```

## Notes

- Please review `AGENTS.md` before making changes to the codebase.
- The local SQLite database (`meridian_transactions.db`) is ignored by Git and recreated automatically if deleted.
