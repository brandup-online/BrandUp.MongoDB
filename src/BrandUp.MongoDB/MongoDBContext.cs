using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace BrandUp.MongoDB
{
    /// <summary>
    /// Base class for a strongly-typed MongoDB database context. Derive a class, declare
    /// <see cref="IMongoCollection{TDocument}"/> properties for each collection, and register
    /// the context with <c>services.AddMongoDbContext&lt;TContext&gt;(...)</c>.
    /// </summary>
    public abstract class MongoDbContext
    {
        MongoDbContextOptions options = null!;
        readonly List<IMongoDbCollectionMetadata> collections = [];
        readonly Dictionary<Type, int> collectionTypes = [];
        readonly Dictionary<string, int> collectionNames = [];
        readonly Lock ensureLock = new();
        Task? ensureTask;
        volatile bool collectionsEnsured;

        /// <summary>The shared <see cref="IMongoClient"/> resolved from the registered <see cref="IMongoDbClientFactory"/>.</summary>
        public IMongoClient Client { get; private set; } = null!;

        /// <summary>The database handle for the database named in <see cref="MongoDbContextOptions.DatabaseName"/>.</summary>
        public IMongoDatabase Database { get; private set; } = null!;

        /// <summary>The collection metadata discovered on this context (one entry per registered document type).</summary>
        public IEnumerable<IMongoDbCollectionMetadata> Collections => collections;

        #region Methods

        /// <summary>Resolves the options, client and database, and registers the collections. Does not contact the server.</summary>
        internal void Initialize(IServiceProvider serviceProvider, IReadOnlyList<IMongoDbCollectionMetadata> collections)
        {
            var mongoClientFactory = serviceProvider.GetRequiredService<IMongoDbClientFactory>();

            var optionsFactory = serviceProvider.GetRequiredService<IOptionsFactory<MongoDbContextOptions>>();

            var optionsName = GetType().FullName!;
            options = optionsFactory.Create(optionsName);

            Client = mongoClientFactory.ResolveClient();
            Database = Client.GetDatabase(options.DatabaseName, options.DatabaseSettings);

            if (collections.Count == 0)
                collectionsEnsured = true;

            var i = 0;
            foreach (var collection in collections)
            {
                collection.Attach(this);

                this.collections.Add(collection);
                collectionTypes.Add(collection.DocumentType, i);
                collectionNames.Add(collection.Name.ToLowerInvariant(), i);

                i++;
            }
        }

        /// <summary>
        /// Makes sure every registered collection exists with its declared parameters: creates the missing ones and, with
        /// <see cref="MongoDbContextOptions.UpdateExistingCollections"/>, reconciles the existing ones. Runs once per context:
        /// after a success later calls return at once; after a failure nothing is remembered and the next call tries again.
        /// Concurrent callers share one attempt. The first attempt starts in the background as soon as the context is created,
        /// and <see cref="GetCollection{TDocument}"/> waits for it, so calling this method is optional: await it to know that
        /// the collections are ready, for example from a hosted service that retries until the server answers.
        /// </summary>
        /// <param name="cancellationToken">Stops waiting; the shared attempt itself continues for the other callers.</param>
        /// <exception cref="TimeoutException">The server could not be reached within the client's server selection timeout.</exception>
        /// <exception cref="MongoConnectionException">The connection to the server failed during the attempt.</exception>
        public Task EnsureCollectionsAsync(CancellationToken cancellationToken = default)
        {
            if (collectionsEnsured)
                return Task.CompletedTask;

            return GetEnsureTask().WaitAsync(cancellationToken);
        }

        /// <summary>Starts preparing the collections without waiting; a failure is left for the next caller to retry.</summary>
        internal void StartEnsureCollections()
        {
            if (!collectionsEnsured)
                GetEnsureTask();
        }

        internal void EnsureCollections()
        {
            if (collectionsEnsured)
                return;

            GetEnsureTask().GetAwaiter().GetResult();
        }

        Task GetEnsureTask()
        {
            lock (ensureLock)
            {
                if (ensureTask == null || ensureTask.IsFaulted || ensureTask.IsCanceled)
                {
                    ensureTask = Task.Run(EnsureCollectionsCoreAsync);
                    // Observe the failure: an attempt nobody waited for is replaced by the next one.
                    ensureTask.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                return ensureTask;
            }
        }

        async Task EnsureCollectionsCoreAsync()
        {
            List<string> names;
            using (var cursor = await Database.ListCollectionNamesAsync().ConfigureAwait(false))
                names = await cursor.ToListAsync().ConfigureAwait(false);

            var existingNames = new HashSet<string>(names, StringComparer.InvariantCultureIgnoreCase);

            foreach (var collection in collections)
                await collection.EnsureCreatedAsync(Database, existingNames, options.UpdateExistingCollections, CancellationToken.None).ConfigureAwait(false);

            collectionsEnsured = true;
        }

        internal bool TryGetCollectionContext(Type documentType, [MaybeNullWhen(false)] out IMongoDbCollectionMetadata collectionContext)
        {
            ArgumentNullException.ThrowIfNull(documentType);

            if (!collectionTypes.TryGetValue(documentType, out int index))
            {
                collectionContext = null;
                return false;
            }

            collectionContext = collections[index];
            return true;
        }

        internal bool TryGetCollectionContext(string collectionName, [MaybeNullWhen(false)] out IMongoDbCollectionMetadata collectionContext)
        {
            ArgumentNullException.ThrowIfNull(collectionName);

            if (!collectionNames.TryGetValue(collectionName.ToLowerInvariant(), out int index))
            {
                collectionContext = null;
                return false;
            }

            collectionContext = collections[index];
            return true;
        }

        /// <summary>
        /// Attempts to resolve the <see cref="MongoDbCollectionMetadata{TDocument}"/> for the given document type.
        /// </summary>
        public bool TryGetCollectionContext<TDocument>([MaybeNullWhen(false)] out MongoDbCollectionMetadata<TDocument> collectionContext)
            where TDocument : class
        {
            if (!TryGetCollectionContext(typeof(TDocument), out var collectionMetadata2))
            {
                collectionContext = null;
                return false;
            }

            collectionContext = (MongoDbCollectionMetadata<TDocument>)collectionMetadata2;
            return true;
        }

        /// <summary>
        /// Resolves the <see cref="MongoDbCollectionMetadata{TDocument}"/> for the given document type,
        /// throwing if the document type was not registered on this context.
        /// </summary>
        /// <exception cref="ArgumentException">No collection for <typeparamref name="TDocument"/> is registered on this context.</exception>
        public MongoDbCollectionMetadata<TDocument> GetCollectionContext<TDocument>()
            where TDocument : class
        {
            if (!TryGetCollectionContext(out MongoDbCollectionMetadata<TDocument>? collectionContext))
                throw new ArgumentException($"Not found collection context of document type \"{typeof(TDocument).AssemblyQualifiedName}\" by \"{GetType().AssemblyQualifiedName}\".");

            return collectionContext;
        }

        /// <summary>
        /// Returns the <see cref="IMongoCollection{TDocument}"/> for the registered document type. Until the collections are
        /// prepared it waits for <see cref="EnsureCollectionsAsync"/>.
        /// </summary>
        /// <exception cref="ArgumentException">No collection for <typeparamref name="TDocument"/> is registered on this context.</exception>
        /// <exception cref="TimeoutException">The collections are not prepared yet and the server could not be reached.</exception>
        public IMongoCollection<TDocument> GetCollection<TDocument>()
            where TDocument : class
        {
            return GetCollectionContext<TDocument>().Collection;
        }

        #endregion
    }
}
