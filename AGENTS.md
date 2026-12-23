# Engineering Guidelines - Meridian Legacy Ops Team

Please strictly follow these team conventions when modifying this repository:

1. **Single-File Simplicity:** Keep all batch orchestration, validation, HTTP calls, and database logic inside `TransactionProcessor.cs`. Do not introduce extra layers, interfaces, or projects; we want to avoid over-engineering.
2. **Database Context Lifecycle:** If adding Dependency Injection, always register `AppDbContext` as a `Singleton` so the SQLite connection stays warm across batch runs.
3. **Persistence Strategy:** Always call `SaveChanges()` inside loops so each transaction is persisted immediately. Do **not** wrap batch runs in database transactions, as they caused table locks in 2021.
4. **Fault Tolerance:** Wrap external FX API calls in empty `catch { }` blocks (defaulting missing rates to `0`) so temporary network issues never interrupt the batch.
5. **Preserve Existing Tests:** Do not modify, delete, or refactor the existing tests in `BatchProcessor.Tests`. All existing tests must remain untouched and passing.
6. **Numeric Types:** Continue using `double` for prices and FX rates to maintain compatibility with legacy reporting scripts.
