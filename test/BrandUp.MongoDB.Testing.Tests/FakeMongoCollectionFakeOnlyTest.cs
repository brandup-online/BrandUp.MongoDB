using System;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Xunit;

namespace BrandUp.MongoDB.Testing.Tests
{
    /// <summary>
    /// Behaviours of the fake itself that the shared collection contract cannot express: unsupported
    /// features, the compiled-predicate fallback and isolation of returned documents. Server semantics
    /// live in the contract tests, which run against both the fake and a real mongod.
    /// </summary>
    public class FakeMongoCollectionFakeOnlyTest
    {
        readonly IMongoDatabase database;
        readonly IMongoCollection<Document> collection;

        public FakeMongoCollectionFakeOnlyTest()
        {
            var client = new FakeMongoClient("mongodb://localhost:27017");
            database = client.GetDatabase("test");
            collection = database.GetCollection<Document>("test");
        }

        static System.Threading.CancellationToken CT => TestContext.Current.CancellationToken;

        void Insert(string id, string name)
        {
            collection.InsertOne(new Document { Id = id, Name = name }, cancellationToken: CT);
        }

        [Fact]
        public void PositionalUpdate_IsNotSupported()
        {
            Insert("a", "x");

            Assert.Throws<NotSupportedException>(() =>
                collection.UpdateOne(new BsonDocument("Name", "x"), new BsonDocument("$set", new BsonDocument("Tags.$", "y")), cancellationToken: CT));
            Assert.Throws<NotSupportedException>(() =>
                collection.UpdateOne(new BsonDocument("_id", "a"), new BsonDocument("$set", new BsonDocument("Tags.$[]", "y")), cancellationToken: CT));
        }

        [Fact]
        public void DecimalArithmeticOutsideSystemDecimal_IsNotSupported()
        {
            var raw = database.GetCollection<BsonDocument>("raw");
            raw.InsertOne(new BsonDocument { { "_id", 1 }, { "v", Decimal128.Parse("1E+40") } }, cancellationToken: CT);

            Assert.Throws<NotSupportedException>(() =>
                raw.UpdateOne(new BsonDocument("_id", 1), new BsonDocument("$inc", new BsonDocument("v", new Decimal128(1))), cancellationToken: CT));
        }

        [Fact]
        public void ReturnedDocuments_AreCopies_UnsavedMutationIsInvisible()
        {
            Insert("a", "open");

            var found = collection.Find(it => it.Id == "a").Single(CT);
            found.Name = "done";

            Assert.Equal(0, collection.CountDocuments(it => it.Name == "done", cancellationToken: CT));
            Assert.Equal(0, collection.CountDocuments(Builders<Document>.Filter.Eq(it => it.Name, "done"), cancellationToken: CT));
            Assert.Equal("open", collection.Find(it => it.Id == "a").Single(CT).Name);
        }

        [Fact]
        public void ExpressionFilter_Untranslatable_FallsBackToPredicate()
        {
            Insert("a", "alpha");
            Insert("b", "beta");

            var matched = collection.Find(it => IsAlpha(it.Name)).ToList(CT);

            Assert.Equal("a", Assert.Single(matched).Id);
        }

        static bool IsAlpha(string name) => name.StartsWith("al", StringComparison.Ordinal);

        [Fact]
        public void ExpressionFilter_FallbackOnEmptyNullable_DoesNotMatch()
        {
            collection.InsertOne(new Document { Id = "a", Name = "a", Age = null }, cancellationToken: CT);
            collection.InsertOne(new Document { Id = "b", Name = "b", Age = 42 }, cancellationToken: CT);

            var matched = collection.Find(it => IsTwoDigits(it.Age!.Value)).ToList(CT);

            Assert.Equal("b", Assert.Single(matched).Id);
        }

        static bool IsTwoDigits(int value) => value is >= 10 and <= 99;

        public class Document
        {
            [BsonId]
            public string Id { get; set; } = null!;
            public string Name { get; set; } = null!;
            public int? Age { get; set; }
        }
    }
}
