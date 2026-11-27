using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Xunit;

namespace BrandUp.MongoDB.Tests
{
    public class IgnoreExtraElementsTests
    {
        [Fact]
        public void ReachableGraph_IncludesDictionaryValues_DocumentGraphUnchanged()
        {
            var builder = new MongoDbContextBuilder<PricedDbContext>(new ServiceCollection());

            Assert.True(builder.HasReachableType(typeof(PricedDocument)));
            Assert.True(builder.HasReachableType(typeof(Price)));
            Assert.True(builder.HasReachableType(typeof(PriceStep)));

            Assert.True(builder.HasDocumentType(typeof(PricedDocument)));
            Assert.False(builder.HasDocumentType(typeof(Price)));
        }

        [Fact]
        public void ReachableGraph_UnwrapsCollectionsNestedInDictionaryValues()
        {
            var builder = new MongoDbContextBuilder<NestedCollectionsDbContext>(new ServiceCollection());

            Assert.True(builder.HasReachableType(typeof(ArrayItem)));
            Assert.True(builder.HasReachableType(typeof(SetItem)));
            Assert.True(builder.HasReachableType(typeof(EnumerableItem)));
            Assert.True(builder.HasReachableType(typeof(NullableItem)));
            Assert.False(builder.HasReachableType(typeof(HashSet<SetItem>)));
            Assert.False(builder.HasReachableType(typeof(ArrayItem[])));
        }

        [Fact]
        public void ReachableGraph_FollowsPublicFields_DocumentGraphUnchanged()
        {
            var builder = new MongoDbContextBuilder<FieldsDbContext>(new ServiceCollection());

            Assert.True(builder.HasReachableType(typeof(FieldItem)));
            Assert.True(builder.HasReachableType(typeof(FieldValue)));
            Assert.False(builder.HasDocumentType(typeof(FieldItem)));
        }

        [Fact]
        public void UnknownElements_Skipped_InTypesReachableThroughFields()
        {
            var services = new ServiceCollection();
            services.AddFakeMongoDb();
            services
                .AddMongoDbContext<FieldsDbContext>(options => options.DatabaseName = "Test")
                .UseIgnoreExtraElements();

            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<FieldsDbContext>();

            var bson = new BsonDocument
            {
                { "_id", "f1" },
                { "Main", new BsonDocument { { "Value", 1 }, { "future", 1 } } },
                { "Values", new BsonDocument("k", new BsonDocument { { "Amount", 2 }, { "future", 1 } }) }
            };

            var document = BsonSerializer.Deserialize<FieldsDocument>(bson);

            Assert.Equal(1, document.Main!.Value);
            Assert.Equal(2, document.Values!["k"].Amount);
        }

        [Fact]
        public void ReachableGraph_CoversCollectionsRegisteredAfterBuild()
        {
            var builder = new MongoDbContextBuilder<PricedDbContext>(new ServiceCollection());
            Assert.False(builder.HasReachableType(typeof(LateItem)));

            builder.AddCollection<LateDocument>();

            Assert.True(builder.HasReachableType(typeof(LateItem)));
        }

        [Fact]
        public void UnknownElements_Skipped_InCollectionsNestedInDictionaryValues()
        {
            var services = new ServiceCollection();
            services.AddFakeMongoDb();
            services
                .AddMongoDbContext<NestedCollectionsDbContext>(options => options.DatabaseName = "Test")
                .UseIgnoreExtraElements();

            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<NestedCollectionsDbContext>();

            var bson = new BsonDocument
            {
                { "_id", "n1" },
                { "Arrays", new BsonDocument("a", new BsonArray { new BsonDocument { { "Value", 1 }, { "future", 1 } } }) },
                { "Sets", new BsonDocument("s", new BsonArray { new BsonDocument { { "Value", 2 }, { "future", 1 } } }) }
            };

            var document = BsonSerializer.Deserialize<NestedCollectionsDocument>(bson);

            Assert.Equal(1, document.Arrays!["a"][0].Value);
            Assert.Equal(2, Assert.Single(document.Sets!["s"]).Value);
        }

        [Fact]
        public void UnrelatedKnownTypes_InDictionaryValues_DoNotBreakContextBuild()
        {
            var builder = new MongoDbContextBuilder<ShapesDbContext>(new ServiceCollection());
            Assert.True(builder.HasDocumentType(typeof(ShapesDocument)));

            var services = new ServiceCollection();
            services.AddFakeMongoDb();
            services
                .AddMongoDbContext<ShapesDbContext>(options => options.DatabaseName = "Test")
                .UseIgnoreExtraElements();

            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ShapesDbContext>();
        }

        [Fact]
        public void UnknownElements_Skipped_EverywhereReachable_OtherConventionsUntouched()
        {
            var services = new ServiceCollection();
            services.AddFakeMongoDb();
            services
                .AddMongoDbContext<PricedDbContext>(options => options.DatabaseName = "Test")
                .UseCamelCaseElementName()
                .UseIgnoreIfNull(true)
                .UseIgnoreExtraElements();

            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<PricedDbContext>();

            var bson = new BsonDocument
            {
                { "_id", "p1" },
                { "future", 1 },
                { "title", "Main" },
                { "prices", new BsonDocument("RUB", new BsonDocument
                    {
                        { "Amount", 10 },
                        { "futureNested", true },
                        { "Steps", new BsonArray { new BsonDocument { { "From", 5 }, { "futureDeep", "x" } } } }
                    })
                }
            };

            var document = BsonSerializer.Deserialize<PricedDocument>(bson);

            Assert.Equal("Main", document.Title);
            Assert.Equal(10, document.Prices!["RUB"].Amount);
            Assert.Equal(5, document.Prices["RUB"].Steps![0].From);

            // Element names and null handling of dictionary values stay as they were before the reachable pack existed.
            var written = document.ToBsonDocument();
            Assert.True(written.Contains("title"));
            var price = written["prices"]["RUB"].AsBsonDocument;
            Assert.True(price.Contains("Amount"));
            Assert.True(price.Contains("Comment"));
            Assert.True(price["Comment"].IsBsonNull);
        }

        public class PricedDbContext : MongoDbContext
        {
            public IMongoCollection<PricedDocument> Priced => GetCollection<PricedDocument>();
        }

        [MongoCollection(CollectionName = "Priced")]
        public class PricedDocument
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public string? Title { get; set; }
            public Dictionary<string, Price>? Prices { get; set; }
        }

        public class Price
        {
            public decimal Amount { get; set; }
            public string? Comment { get; set; }
            public List<PriceStep>? Steps { get; set; }
        }

        public class PriceStep
        {
            public int From { get; set; }
        }

        [MongoCollection(CollectionName = "Late")]
        public class LateDocument
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public Dictionary<string, LateItem>? Items { get; set; }
        }

        public class LateItem
        {
            public int Value { get; set; }
        }

        public class FieldsDbContext : MongoDbContext
        {
            public IMongoCollection<FieldsDocument> Fields => GetCollection<FieldsDocument>();
        }

        [MongoCollection(CollectionName = "Fields")]
        public class FieldsDocument
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public FieldItem? Main;
            public Dictionary<string, FieldValue>? Values;
        }

        public class FieldItem
        {
            public int Value { get; set; }
        }

        public class FieldValue
        {
            public int Amount { get; set; }
        }

        public class NestedCollectionsDbContext : MongoDbContext
        {
            public IMongoCollection<NestedCollectionsDocument> Nested => GetCollection<NestedCollectionsDocument>();
        }

        [MongoCollection(CollectionName = "Nested")]
        public class NestedCollectionsDocument
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public Dictionary<string, ArrayItem[]>? Arrays { get; set; }
            public Dictionary<string, HashSet<SetItem>>? Sets { get; set; }
            public Dictionary<string, IEnumerable<EnumerableItem>>? Enumerables { get; set; }
            public Dictionary<string, NullableItem?>? Nullables { get; set; }
        }

        public class ArrayItem
        {
            public int Value { get; set; }
        }

        public class SetItem
        {
            public int Value { get; set; }
        }

        public class EnumerableItem
        {
            public int Value { get; set; }
        }

        public struct NullableItem
        {
            public int Value { get; set; }
        }

        public class ShapesDbContext : MongoDbContext
        {
            public IMongoCollection<ShapesDocument> Shapes => GetCollection<ShapesDocument>();
        }

        [MongoCollection(CollectionName = "Shapes")]
        public class ShapesDocument
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public Dictionary<string, IShape>? Shapes { get; set; }
        }

        // The known type is not a subclass: the document graph never visits dictionary values, so this used to build.
        [BsonKnownTypes(typeof(Circle))]
        public class IShape
        {
        }

        public class Circle
        {
            public double Radius { get; set; }
        }
    }
}
