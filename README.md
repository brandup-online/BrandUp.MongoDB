# BrandUp.MongoDB

[![Build Status](https://dev.azure.com/brandup/BrandUp%20Core/_apis/build/status/BrandUp.Worker?branchName=master)](https://dev.azure.com/brandup/BrandUp%20Core/_build/latest?definitionId=14&branchName=master)

A thin, DI-friendly layer on top of the official `MongoDB.Driver` that gives you EF-style
database contexts, automatic collection registration, conventions, transactions, and
ergonomic test helpers.

## Installation

NuGet: [BrandUp.MongoDB](https://www.nuget.org/packages/BrandUp.MongoDB/)

```pwsh
dotnet add package BrandUp.MongoDB
```

Targets .NET 11.

## Define a context

Declare a class deriving from `MongoDbContext`. Each `IMongoCollection<TDocument>`
property is auto-registered as a collection. Mark every document with
`[MongoCollection]`.

```csharp
using BrandUp.MongoDB;
using MongoDB.Driver;

public class WebSiteDbContext : MongoDbContext, ICommentsDbContext
{
    public IMongoCollection<ArticleDocument> Articles => GetCollection<ArticleDocument>();
    public IMongoCollection<CommentDocument> Comments => GetCollection<CommentDocument>();
}

public interface ICommentsDbContext
{
    IMongoCollection<CommentDocument> Comments { get; }
}

[MongoCollection(CollectionName = "Articles")]
public class ArticleDocument { /* ... */ }

[MongoCollection(CollectionName = "Comments")]
public class CommentDocument { /* ... */ }
```

## Register with DI

```csharp
services.AddMongoDb(options =>
{
    options.ConnectionString = "mongodb://localhost:27017";
});

services
    .AddMongoDbContext<WebSiteDbContext>(options =>
    {
        options.DatabaseName = "WebSite";
    })
    .AddExtension<WebSiteDbContext, ICommentsDbContext>()
    .UseCamelCaseElementName()
    .UseIgnoreIfNull(true)
    .UseIgnoreIfDefault(false)
    .UseIgnoreExtraElements();
```

Conventions apply to the document types reachable from the context: collection documents,
their known subtypes, base types, nested objects, list and array items. Dictionary values are
not part of that graph, so `UseCamelCaseElementName` and the null/default handling leave them as they are.

`UseIgnoreExtraElements()` is opt-in. With it, an element the class does not declare is skipped
instead of failing the whole document with `FormatException`. This covers a field written by a newer
application version during a rolling deploy or after a rollback. It applies to dictionary values and
the types nested in them too. A skipped element is dropped when the document is replaced as a whole;
declare a `[BsonExtraElements] BsonDocument ExtraElements` member on the document to keep it.

## Resolve and use

```csharp
var dbContext = serviceProvider.GetRequiredService<WebSiteDbContext>();
var commentsDbContext = serviceProvider.GetRequiredService<ICommentsDbContext>();

await dbContext.Articles.InsertOneAsync(new ArticleDocument { /* ... */ });
```

## When MongoDB is unavailable

Resolving a context never waits for the server, so the context, and the host that resolves it at start-up,
comes up even while MongoDB is down or still starting.

Collections are prepared in the background as soon as the context is created: the context lists the database's
collections once, creates the missing ones with their declared parameters and, with `UpdateExistingCollections`,
reconciles the existing ones. A successful preparation is not repeated for the lifetime of the context.
`GetCollection`, the collection properties and `IMongoDbCollectionMetadata.Collection` wait for it, so a
collection is never handed out before it exists with its declared parameters.

While the server is unreachable, that wait ends with the driver's `TimeoutException` (`A timeout occurred
after 30000ms selecting a server`), just like any query would. Nothing is remembered from a failed attempt:
the next call tries again, and once the server is back the context works without a process restart.
Callers that arrive while an attempt is in progress wait for that attempt instead of starting their own.

Two cases still need the collections to exist first. A write that bypasses the context
(`Database.GetCollection<T>("name")`, another application) creates a missing collection implicitly, without its
declared parameters. A collection created while a multi-document transaction is open makes that transaction fail
with a transient error. Await `EnsureCollectionsAsync` at start-up to rule both out; a hosted service that retries
until the server answers keeps the host itself independent of the database:

```csharp
public class MongoDbWarmUp(WebSiteDbContext dbContext, ILogger<MongoDbWarmUp> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (true)
        {
            try
            {
                await dbContext.EnsureCollectionsAsync(stoppingToken);
                return;
            }
            catch (Exception ex) when (ex is TimeoutException or MongoConnectionException)
            {
                logger.LogWarning(ex, "MongoDB is not available, retrying in {Delay}.", delay);
                await Task.Delay(delay, stoppingToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromMinutes(1).Ticks));
            }
        }
    }
}
```

The driver reconnects on its own after an outage. How long one call waits for the server is set in the
connection string: `serverSelectionTimeoutMS` (default 30 s) and `connectTimeoutMS` (default 30 s), for example
`mongodb://db:27017/?serverSelectionTimeoutMS=5000`.

A `BackgroundService` whose `ExecuteAsync` throws stops the whole host by default
(`HostOptions.BackgroundServiceExceptionBehavior = StopHost`). Catch `TimeoutException` and
`MongoConnectionException` inside long-running workers and retry, as above, rather than letting them escape.

## Transactions (`await using`)

`MongoDbSession` is registered per DI scope. `ITransactionFactory` and
`IClientSessionHandle` are exposed alongside it. The transaction handle implements
both `IDisposable` and `IAsyncDisposable`, so prefer `await using` — that flows
the rollback path through `AbortTransactionAsync` instead of blocking the thread.

```csharp
using var scope = serviceProvider.CreateAsyncScope();
var dbContext = scope.ServiceProvider.GetRequiredService<WebSiteDbContext>();
var transactionFactory = scope.ServiceProvider.GetRequiredService<ITransactionFactory>();
var session = scope.ServiceProvider.GetRequiredService<IClientSessionHandle>();

await using var transaction = await transactionFactory.BeginAsync(ct);

await dbContext.Articles.InsertOneAsync(session, new ArticleDocument { /* ... */ }, cancellationToken: ct);

await transaction.CommitAsync(ct);
// If CommitAsync is not reached (exception, early return), DisposeAsync aborts the transaction.
```

## Collection parameters

Collection parameters can be declared right where the collection is registered — on the
document — instead of being scattered across application start-up. Two complementary ways:

### 1. On the `[MongoCollection]` attribute (constants)

```csharp
[MongoCollection(CollectionName = "events",
    Capped = true, CappedMaxSize = 16 * 1024 * 1024, CappedMaxDocuments = 100_000,
    ChangeStreamPreAndPostImages = true,
    BlockCompressor = MongoBlockCompressor.Zstd)]
public class EventDocument { /* ... */ }
```

### 2. On the document via `IMongoCollectionConfiguration` (full, programmatic)

Implement the interface to express anything the attribute can't — notably document
validation. Declaring it on a *base* document applies the configuration to every derived
document mapped to a collection.

```csharp
[MongoCollection(CollectionName = "people")]
public class PersonDocument : IMongoCollectionConfiguration
{
    [BsonElement("name")] public string? Name { get; set; }

    public static void Configure(MongoCollectionConfigurationBuilder builder)
    {
        builder.Capped(maxSize: 16 * 1024 * 1024);
        builder.Validation(
            new BsonDocument("$jsonSchema", new BsonDocument
            {
                { "bsonType", "object" },
                { "required", new BsonArray { "name" } }
            }),
            DocumentValidationLevel.Strict,
            DocumentValidationAction.Error);
        builder.ChangeStreamPreAndPostImages();
    }
}
```

Most exposed parameters are ones MongoDB can change on an existing collection **quickly**
(metadata-only, no scan or rewrite): document validation, capped size/max, and change-stream
pre/post images. A couple of create-only options that are still plain constants are also
supported — the capped flag and the WiredTiger `BlockCompressor` — and are applied only when
the collection is created, never reconciled. Remaining immutable options (collation, clustered
index) and indexes — including TTL — are deliberately out of scope.

### Updating already-existing collections

By default parameters are applied only when a collection is **created**. Enable
`UpdateExistingCollections` to also reconcile declared parameters onto an existing
collection (via the `collMod` command) when the context prepares its collections (see
[When MongoDB is unavailable](#when-mongodb-is-unavailable)). Only fields that
actually differ are sent, so it is a no-op when nothing changed.

```csharp
services.AddMongoDbContext<WebSiteDbContext>(options =>
{
    options.DatabaseName = "WebSite";
    options.UpdateExistingCollections = true;
});
```

> Disabled by default to avoid unexpected schema changes against a live database. Note that
> MongoDB rounds a capped collection's size up to a multiple of 256 bytes — declare sizes on
> that boundary to avoid a harmless `collMod` resize every time a process prepares its collections.

### Escape hatch — raw driver options from DI

For environment-specific tweaks you can still reach the raw driver options. These hooks run
*after* the declared parameters, so they win on conflict. `configureCreate` only fires when
the collection is about to be created.

```csharp
services
    .AddMongoDbContext<WebSiteDbContext>(options => options.DatabaseName = "WebSite")
    .ConfigureCollection<ArticleDocument>(
        configureSettings: s => s.ReadPreference = ReadPreference.SecondaryPreferred,
        configureCreate:   c => c.Capped = false);
```

## Testing

### In-memory fakes — `BrandUp.MongoDB.Testing`

NuGet: [BrandUp.MongoDB.Testing](https://www.nuget.org/packages/BrandUp.MongoDB.Testing/)

```csharp
services.AddFakeMongoDb();
```

Fast and dependency-free; no MongoDB process required. Suitable when you only need
the in-memory shape of the driver API — many advanced operators (aggregation, change
streams, full filter pipelines) are intentionally not implemented.

### Real `mongod` — `BrandUp.MongoDB.Testing.EphemeralMongo`

NuGet: [BrandUp.MongoDB.Testing.EphemeralMongo](https://www.nuget.org/packages/BrandUp.MongoDB.Testing.EphemeralMongo/)

```csharp
services.AddEphemeralMongoDb();
```

Spins up a real ephemeral `mongod` (single-node replica set, so transactions work)
via [EphemeralMongo](https://github.com/asimmon/ephemeral-mongo). Pick this for
integration tests where you want the actual driver behaviour.

### Real `mongod` via Mongo2Go — `BrandUp.MongoDB.Testing.Mongo2Go`

NuGet: [BrandUp.MongoDB.Testing.Mongo2Go](https://www.nuget.org/packages/BrandUp.MongoDB.Testing.Mongo2Go/)

```csharp
services.AddTestMongoDb();
```

The same idea as the package above, but the `mongod` process is managed by
[Mongo2Go](https://github.com/Mongo2Go/Mongo2Go) instead. Registers
`Mongo2GoDbClientFactory` as the `IMongoDbClientFactory`.
