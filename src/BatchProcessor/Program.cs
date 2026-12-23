using BatchProcessor;

// Ensure historical SQLite DB (25,000 rows) and incoming batch file (5,000 rows) exist
DataSeeder.EnsureSeeded();

// Run the morning securities transaction batch processor
var processor = new TransactionProcessor();
processor.RunMorningBatch();
