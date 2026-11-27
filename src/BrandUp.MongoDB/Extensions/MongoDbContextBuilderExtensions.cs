using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson.Serialization.Conventions;

namespace BrandUp.MongoDB
{
    /// <summary>Fluent helpers for <see cref="MongoDbContextBuilder{TContext}"/>; each returns the builder it was called on.</summary>
    public static class MongoDbContextBuilderExtensions
    {
        /// <summary>
        /// Registers an additional service alias that resolves to the same <typeparamref name="TContext"/> instance.
        /// Useful for exposing a context behind a narrow capability interface.
        /// </summary>
        public static MongoDbContextBuilder<TContext> AddExtension<TContext, TExtension>(this MongoDbContextBuilder<TContext> builder)
            where TContext : MongoDbContext, TExtension
            where TExtension : class
        {
            builder.Services.AddTransient<TExtension>(s => s.GetRequiredService<TContext>());

            return builder;
        }

        /// <summary>Serialises element names in camelCase for all document types reachable from this context.</summary>
        public static MongoDbContextBuilder<TContext> UseCamelCaseElementName<TContext>(this MongoDbContextBuilder<TContext> builder)
            where TContext : MongoDbContext
        {
            builder.Conventions.Add(new CamelCaseElementNameConvention());

            return builder;
        }

        /// <summary>Configures null-handling: when true, null property values are omitted from the BSON document.</summary>
        public static MongoDbContextBuilder<TContext> UseIgnoreIfNull<TContext>(this MongoDbContextBuilder<TContext> builder, bool ignoreIfNull)
            where TContext : MongoDbContext
        {
            builder.Conventions.Add(new IgnoreIfNullConvention(ignoreIfNull));

            return builder;
        }

        /// <summary>
        /// Lets documents carrying elements their class does not declare be read: such elements are skipped instead of failing
        /// the whole document with <c>FormatException</c>. Typical source is a newer application version writing a field the running
        /// one does not know yet. Applies to every type reachable from the context, dictionary values included
        /// (<see cref="MongoDbContextBuilder{TContext}.ReachableTypeConventions"/>). Skipped elements are lost when the document is replaced
        /// as a whole, unless its class declares a <c>[BsonExtraElements]</c> member to keep them.
        /// </summary>
        public static MongoDbContextBuilder<TContext> UseIgnoreExtraElements<TContext>(this MongoDbContextBuilder<TContext> builder)
            where TContext : MongoDbContext
        {
            builder.ReachableTypeConventions.Add(new IgnoreExtraElementsConvention(true));

            return builder;
        }

        /// <summary>Configures default-value handling: when true, default(T) property values are omitted from the BSON document.</summary>
        public static MongoDbContextBuilder<TContext> UseIgnoreIfDefault<TContext>(this MongoDbContextBuilder<TContext> builder, bool ignoreIfDefault)
            where TContext : MongoDbContext
        {
            builder.Conventions.Add(new IgnoreIfDefaultConvention(ignoreIfDefault));

            return builder;
        }
    }
}
