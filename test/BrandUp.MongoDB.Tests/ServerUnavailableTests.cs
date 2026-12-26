using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using BrandUp.MongoDB.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using Xunit;

namespace BrandUp.MongoDB.Tests
{
    public class ServerUnavailableTests
    {
        static ServiceProvider CreateProvider(SwitchableMongoDbClientFactory factory)
        {
            var services = new ServiceCollection();
            services
                .AddSingleton<TestService>()
                .AddSingleton<IMongoDbClientFactory>(factory);
            services.AddMongoDbContext<TestDbContext>(options => options.DatabaseName = "Test");

            return services.BuildServiceProvider();
        }

        static List<string> ListCreatedCollections(SwitchableMongoDbClientFactory factory)
        {
            return factory.InnerClient.GetDatabase("Test").ListCollectionNames().ToList().Select(name => name.ToLowerInvariant()).Order().ToList();
        }

        [Fact]
        public void Build_FailedInitialization_IsNotRemembered_RetryGivesWorkingContext()
        {
            var factory = new SwitchableMongoDbClientFactory { ResolveFailures = 1 };
            using var provider = CreateProvider(factory);

            Assert.Throws<TimeoutException>(() => provider.GetRequiredService<TestDbContext>());

            var dbContext = provider.GetRequiredService<TestDbContext>();

            Assert.NotNull(dbContext.Client);
            Assert.NotNull(dbContext.Database);
            Assert.Equal(3, dbContext.Collections.Count());
            Assert.NotNull(dbContext.Documents);
            Assert.NotNull(dbContext.Articles);
            Assert.NotNull(dbContext.Tasks);
            Assert.Same(dbContext, provider.GetRequiredService<TestDbContext>());
        }

        [Fact]
        public async Task Resolve_ServerNotAnswering_DoesNotWaitForServer()
        {
            using var serverGate = new ManualResetEventSlim();
            var factory = new SwitchableMongoDbClientFactory { ServerGate = serverGate };
            using var provider = CreateProvider(factory);

            try
            {
                var dbContext = await Task.Run(() => provider.GetRequiredService<TestDbContext>(), TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                Assert.NotNull(dbContext.Database);
            }
            finally
            {
                serverGate.Set();
            }
        }

        [Fact]
        public async Task Resolve_ServerAvailable_CreatesCollectionsWithoutWaitingForFirstUse()
        {
            var factory = new SwitchableMongoDbClientFactory();
            using var provider = CreateProvider(factory);

            provider.GetRequiredService<TestDbContext>();

            await factory.WaitForCollectionsAsync(3, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { "article", "documents", "tasks" }, ListCreatedCollections(factory));
        }

        [Fact]
        public void CollectionMetadata_ReadsHandleThroughContext()
        {
            var factory = new SwitchableMongoDbClientFactory { ServerAvailable = false };
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();
            var metadata = dbContext.GetCollectionContext<TaskDocument>();

            Assert.Throws<TimeoutException>(() => metadata.Collection);

            factory.ServerAvailable = true;

            Assert.NotNull(metadata.Collection);
        }

        [Fact]
        public void GetCollection_ServerUnavailable_Throws_ThenWorksOnceServerReturns()
        {
            var factory = new SwitchableMongoDbClientFactory { ServerAvailable = false };
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();

            Assert.Throws<TimeoutException>(() => dbContext.Tasks);
            Assert.Throws<TimeoutException>(() => dbContext.Documents);

            factory.ServerAvailable = true;

            Assert.NotNull(dbContext.Tasks);
            Assert.NotNull(dbContext.Documents);
            Assert.NotNull(dbContext.Articles);
            Assert.Equal(new[] { "article", "documents", "tasks" }, ListCreatedCollections(factory));
        }

        [Fact]
        public async Task EnsureCollectionsAsync_ServerUnavailable_Throws_ThenRetrySucceeds()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var factory = new SwitchableMongoDbClientFactory { ServerAvailable = false };
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();

            await Assert.ThrowsAsync<TimeoutException>(() => dbContext.EnsureCollectionsAsync(cancellationToken));

            factory.ServerAvailable = true;
            await dbContext.EnsureCollectionsAsync(cancellationToken);

            Assert.Equal(new[] { "article", "documents", "tasks" }, ListCreatedCollections(factory));
        }

        [Fact]
        public async Task EnsureCollections_FailsMidway_RetryCreatesTheRest()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var factory = new SwitchableMongoDbClientFactory { CreateCollectionFailuresAfter = 1 };
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();

            await Assert.ThrowsAsync<TimeoutException>(() => dbContext.EnsureCollectionsAsync(cancellationToken));
            Assert.Equal(new[] { "documents" }, ListCreatedCollections(factory));

            await Assert.ThrowsAsync<TimeoutException>(() => dbContext.EnsureCollectionsAsync(cancellationToken));
            Assert.Equal(new[] { "documents" }, ListCreatedCollections(factory));

            factory.CreateCollectionFailuresAfter = null;
            await dbContext.EnsureCollectionsAsync(cancellationToken);

            Assert.Equal(new[] { "article", "documents", "tasks" }, ListCreatedCollections(factory));
        }

        [Fact]
        public async Task EnsureCollections_ListsCollectionsOncePerContext()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var factory = new SwitchableMongoDbClientFactory();
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();

            _ = dbContext.Documents;
            _ = dbContext.Articles;
            _ = dbContext.Tasks;
            await dbContext.EnsureCollectionsAsync(cancellationToken);
            await dbContext.EnsureCollectionsAsync(cancellationToken);

            Assert.Equal(1, factory.ListCollectionNamesCalls);
        }

        [Fact]
        public async Task EnsureCollectionsAsync_ConcurrentCallers_ShareOneFailedAttempt()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            using var serverGate = new ManualResetEventSlim();
            var factory = new SwitchableMongoDbClientFactory { ServerAvailable = false, ServerGate = serverGate };
            using var provider = CreateProvider(factory);
            var dbContext = provider.GetRequiredService<TestDbContext>();

            var callers = Enumerable.Range(0, 8).Select(_ => dbContext.EnsureCollectionsAsync(cancellationToken)).ToArray();
            serverGate.Set();

            foreach (var caller in callers)
                await Assert.ThrowsAsync<TimeoutException>(() => caller);

            // The background attempt started on resolve is the one every caller waited for.
            Assert.Equal(1, factory.ServerCalls);
        }
    }

    /// <summary>
    /// Wraps the in-memory fake so a test can take the "server" away: while <see cref="ServerAvailable"/> is false every
    /// database call that would reach the server throws the driver's server selection <see cref="TimeoutException"/>.
    /// </summary>
    public class SwitchableMongoDbClientFactory : IMongoDbClientFactory
    {
        const string ServerSelectionTimeoutMessage = "A timeout occurred after 30000ms selecting a server.";

        int resolveFailures;
        int serverCalls;
        int listCollectionNamesCalls;
        int createCollectionCalls;

        public FakeMongoClient InnerClient { get; } = new(MongoDbDefaults.LocalConnectionString);
        public bool ServerAvailable { get; set; } = true;
        public int ResolveFailures { get => resolveFailures; set => resolveFailures = value; }
        /// <summary>Lets this many collections be created, then fails every further creation.</summary>
        public int? CreateCollectionFailuresAfter { get; set; }
        /// <summary>When set, a call that reaches the server waits for the gate, whether it then succeeds or times out.</summary>
        public ManualResetEventSlim? ServerGate { get; set; }
        public int ServerCalls => serverCalls;
        public int ListCollectionNamesCalls => listCollectionNamesCalls;

        public IMongoClient ResolveClient()
        {
            if (Interlocked.Decrement(ref resolveFailures) >= 0)
                throw new TimeoutException(ServerSelectionTimeoutMessage);

            var client = DispatchProxy.Create<IMongoClient, ClientProxy>();
            ((ClientProxy)(object)client).Owner = this;
            return client;
        }

        internal object? OnDatabaseCall(IMongoDatabase target, MethodInfo method, object?[]? args)
        {
            var name = method.Name;
            var local = name.StartsWith("get_") || name.StartsWith("With") || name == nameof(IMongoDatabase.GetCollection);
            if (!local)
            {
                Interlocked.Increment(ref serverCalls);
                ServerGate?.Wait();
                if (!ServerAvailable)
                    throw new TimeoutException(ServerSelectionTimeoutMessage);

                if (name.StartsWith(nameof(IMongoDatabase.ListCollectionNames)))
                    Interlocked.Increment(ref listCollectionNamesCalls);

                if (name.StartsWith(nameof(IMongoDatabase.CreateCollection))
                    && Interlocked.Increment(ref createCollectionCalls) > CreateCollectionFailuresAfter)
                    throw new TimeoutException(ServerSelectionTimeoutMessage);
            }

            return Forward(target, method, args);
        }

        /// <summary>Waits until the given number of collections exist, for preparation that runs in the background.</summary>
        public async Task WaitForCollectionsAsync(int count, CancellationToken cancellationToken)
        {
            var database = InnerClient.GetDatabase("Test");
            while ((await (await database.ListCollectionNamesAsync(cancellationToken: cancellationToken)).ToListAsync(cancellationToken)).Count < count)
                await Task.Delay(10, cancellationToken);
        }

        internal static object? Forward(object target, MethodInfo method, object?[]? args)
        {
            try
            {
                return method.Invoke(target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        public class ClientProxy : DispatchProxy
        {
            internal SwitchableMongoDbClientFactory Owner = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                var result = Forward(Owner.InnerClient, targetMethod!, args);
                if (targetMethod!.Name != nameof(IMongoClient.GetDatabase))
                    return result;

                var database = DispatchProxy.Create<IMongoDatabase, DatabaseProxy>();
                var proxy = (DatabaseProxy)(object)database;
                proxy.Owner = Owner;
                proxy.Target = (IMongoDatabase)result!;
                return database;
            }
        }

        public class DatabaseProxy : DispatchProxy
        {
            internal SwitchableMongoDbClientFactory Owner = null!;
            internal IMongoDatabase Target = null!;

            protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            {
                return Owner.OnDatabaseCall(Target, targetMethod!, args);
            }
        }
    }
}
