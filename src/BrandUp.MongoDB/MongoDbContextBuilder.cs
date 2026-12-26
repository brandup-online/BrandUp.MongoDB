using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Bson.Serialization.Conventions;
using MongoDB.Driver;

namespace BrandUp.MongoDB
{
    /// <summary>
    /// Configures a registered <see cref="MongoDbContext"/>: its collections and the BSON conventions of the types
    /// reachable from it. Returned by <c>AddMongoDbContext</c>; the fluent helpers in
    /// <see cref="MongoDbContextBuilderExtensions"/> keep the builder type through a call chain.
    /// </summary>
    /// <typeparam name="TContext">The concrete context type.</typeparam>
    public class MongoDbContextBuilder<TContext>
        where TContext : MongoDbContext
    {
        readonly static Type MongoCollectionType = typeof(IMongoCollection<>);
        readonly static Type MongoCollectionMetadataType = typeof(MongoDbCollectionMetadata<>);

        readonly List<IMongoDbCollectionMetadata> collections = [];
        readonly Dictionary<Type, int> collectionTypes = [];
        readonly Dictionary<string, int> collectionNames = [];
        readonly HashSet<Type> documentTypes = [];
        readonly HashSet<Type> reachableTypes = [];
        int reachableTypesBuiltFor;
        TContext? dbContext;

        public MongoDbContextBuilder(IServiceCollection services)
        {
            Services = services ?? throw new ArgumentNullException(nameof(services));
            ContextType = typeof(TContext);

            AddContextCollections();
        }

        #region Helpers

        void AddContextCollections()
        {
            var properties = ContextType.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.GetProperty);
            foreach (var property in properties)
            {
                var propertyType = property.PropertyType;
                if (!propertyType.IsConstructedGenericType)
                    continue;
                if (propertyType.GetGenericTypeDefinition() != MongoCollectionType)
                    continue;

                var documentType = propertyType.GenericTypeArguments[0];

                RegisterCollection(documentType);
            }
        }

        void AddDocumentType(Type type) => AddType(type, documentTypes, reachable: false);

        /// <summary>Whether the type is reachable; safe to call from the convention registry while serializers are built.</summary>
        bool IsReachableType(Type type)
        {
            lock (reachableTypes)
                return GetReachableTypes().Contains(type);
        }

        HashSet<Type> GetReachableTypes()
        {
            // Built on demand so that contexts not using ReachableTypeConventions keep the startup behavior of the document graph.
            for (; reachableTypesBuiltFor < collections.Count; reachableTypesBuiltFor++)
                AddType(collections[reachableTypesBuiltFor].DocumentType, reachableTypes, reachable: true);

            return reachableTypes;
        }

        /// <summary>Types a member of the given type exposes to serialization: array, collection and Nullable arguments are unwrapped at any depth.</summary>
        static IEnumerable<Type> GetReachableMemberTypes(Type memberType)
        {
            if (Type.GetTypeCode(memberType) != TypeCode.Object)
                yield break;

            if (memberType.IsArray)
            {
                var elementType = memberType.GetElementType();
                if (elementType != null)
                {
                    foreach (var type in GetReachableMemberTypes(elementType))
                        yield return type;
                }
                yield break;
            }

            if (memberType.IsGenericType
                && (typeof(IEnumerable).IsAssignableFrom(memberType) || memberType.GetGenericTypeDefinition() == typeof(Nullable<>)))
            {
                foreach (var argument in memberType.GenericTypeArguments)
                {
                    foreach (var type in GetReachableMemberTypes(argument))
                        yield return type;
                }
                yield break;
            }

            yield return memberType;
        }

        void AddType(Type type, HashSet<Type> types, bool reachable)
        {
            if (types.Contains(type) || type == typeof(object))
                return;

            types.Add(type);

            foreach (var propertyInfo in type.GetProperties(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.GetProperty | BindingFlags.SetProperty))
            {
                var propertyType = propertyInfo.PropertyType;

                if (reachable)
                {
                    foreach (var memberType in GetReachableMemberTypes(propertyType))
                        AddType(memberType, types, reachable);
                    continue;
                }

                var code = Type.GetTypeCode(propertyType);
                switch (code)
                {
                    case TypeCode.Object:
                        {
                            if (propertyType.IsGenericType)
                            {
                                if (typeof(IEnumerable).IsAssignableFrom(propertyType) || propertyType.GetGenericTypeDefinition() == typeof(Nullable<>))
                                {
                                    AddType(propertyType.GenericTypeArguments[0], types, reachable);
                                    break;
                                }
                            }
                            else if (propertyType.IsArray)
                            {
                                var elementType = propertyType.GetElementType();
                                if (elementType != null)
                                    AddType(elementType, types, reachable);
                                break;
                            }

                            AddType(propertyType, types, reachable);

                            break;
                        }
                }
            }

            foreach (var knownTypeAttribute in type.GetCustomAttributes<BsonKnownTypesAttribute>(false))
            {
                foreach (var knownType in knownTypeAttribute.KnownTypes)
                {
                    // Validation belongs to the document graph; the reachable graph only widens where conventions apply.
                    if (!reachable && !knownType.IsSubclassOf(type))
                        throw new InvalidOperationException($"Type {knownType.FullName} is not overide {type.FullName}.");

                    AddType(knownType, types, reachable);
                }

            }

            foreach (var knownTypeAttribute in type.GetCustomAttributes<KnownTypeAttribute>(false))
            {
                var knownType = knownTypeAttribute.Type;
                if (knownType == null)
                    continue;

                if (!reachable && !knownType.IsSubclassOf(type))
                    throw new InvalidOperationException($"Type {knownType.FullName} is not overide {type.FullName}.");

                AddType(knownType, types, reachable);
            }

            // The class map serializes public fields too; the document graph keeps its property-only shape.
            if (reachable)
            {
                foreach (var fieldInfo in type.GetFields(BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.Public))
                {
                    foreach (var memberType in GetReachableMemberTypes(fieldInfo.FieldType))
                        AddType(memberType, types, reachable);
                }
            }

            if (type.BaseType != null)
                AddType(type.BaseType, types, reachable);
        }

        void RegisterConventions(string name)
        {
            ConventionRegistry.Remove(name);
            ConventionRegistry.Register(name, Conventions, documentTypes.Contains);

            var reachableName = name + ".Reachable";
            ConventionRegistry.Remove(reachableName);
            if (ReachableTypeConventions.Conventions.Any())
                ConventionRegistry.Register(reachableName, ReachableTypeConventions, IsReachableType);
        }

        #endregion

        #region Configuration

        /// <summary>The DI container being configured.</summary>
        public IServiceCollection Services { get; }

        /// <summary>Concrete <see cref="MongoDbContext"/> subclass being built.</summary>
        public Type ContextType { get; }

        /// <summary>Conventions accumulated for the document types reachable from this context.</summary>
        public ConventionPack Conventions { get; } = [];

        /// <summary>
        /// Conventions for every type reachable from this context, including dictionary values and the types nested in them.
        /// Kept apart from <see cref="Conventions"/>: the document graph behind that pack stops at the dictionary key, and widening
        /// it would change element names and null handling of dictionary values for existing data.
        /// </summary>
        public ConventionPack ReachableTypeConventions { get; } = [];

        /// <summary>Collection metadata discovered or explicitly registered on the builder.</summary>
        public IEnumerable<IMongoDbCollectionMetadata> Collections => collections;

        /// <summary>Registers an additional collection by document type.</summary>
        public MongoDbContextBuilder<TContext> RegisterCollection(Type documentType)
        {
            ArgumentNullException.ThrowIfNull(documentType);
            if (!documentType.IsClass)
                throw new ArgumentException("Document type require is class.");

            if (collectionTypes.ContainsKey(documentType))
                throw new ArgumentException($"Collection document type {documentType.AssemblyQualifiedName} already registered.");

            var documentAttribute = documentType.GetCustomAttribute<MongoCollectionAttribute>(false);
            if (documentAttribute == null)
                throw new ArgumentException($"Document type {documentType.AssemblyQualifiedName} not contain {nameof(MongoCollectionAttribute)} attribute.");

            var collectionMetadataType = MongoCollectionMetadataType.MakeGenericType(documentType);
            IMongoDbCollectionMetadata collectionMetadata;
            try
            {
                collectionMetadata = (IMongoDbCollectionMetadata)Activator.CreateInstance(collectionMetadataType, true)!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                // Surface configuration errors (e.g. an invalid MongoCollectionAttribute) without the reflection wrapper.
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw; // unreachable
            }

            var index = collections.Count;
            collections.Add(collectionMetadata);
            collectionTypes.Add(documentType, index);
            collectionNames.Add(collectionMetadata.Name.ToLowerInvariant(), index);

            AddDocumentType(documentType);

            return this;
        }

        /// <summary>Registers an extra document type as a collection, beyond what was auto-discovered from the context properties.</summary>
        public MongoDbContextBuilder<TContext> AddCollection<TDocument>()
            where TDocument : class
        {
            return RegisterCollection(typeof(TDocument));
        }

        /// <summary>
        /// Customises the <see cref="MongoCollectionSettings"/> and/or <see cref="CreateCollectionOptions"/>
        /// used when the collection for <typeparamref name="TDocument"/> is resolved.
        /// </summary>
        /// <typeparam name="TDocument">The document type previously registered on the builder.</typeparam>
        /// <param name="configureSettings">Optional hook applied to <see cref="MongoCollectionSettings"/> before the collection is fetched.</param>
        /// <param name="configureCreate">Optional hook applied to <see cref="CreateCollectionOptions"/> when the collection is missing and about to be created.</param>
        /// <exception cref="InvalidOperationException">Thrown if no collection for <typeparamref name="TDocument"/> has been registered.</exception>
        public MongoDbContextBuilder<TContext> ConfigureCollection<TDocument>(
            Action<MongoCollectionSettings>? configureSettings = null,
            Action<CreateCollectionOptions>? configureCreate = null)
            where TDocument : class
        {
            var metadata = collections.OfType<MongoDbCollectionMetadata<TDocument>>().FirstOrDefault()
                ?? throw new InvalidOperationException($"Collection for document type {typeof(TDocument).FullName} is not registered.");

            if (configureSettings != null)
                metadata.ConfigureSettings = configureSettings;
            if (configureCreate != null)
                metadata.ConfigureCreate = configureCreate;

            return this;
        }

        #endregion

        #region Queries

        /// <summary>Returns true if a collection for the given document type is already registered.</summary>
        public bool HasCollectionType(Type documentType)
        {
            return collectionTypes.ContainsKey(documentType);
        }

        /// <summary>Returns true if the type is reachable from the context, dictionary values included (see <see cref="ReachableTypeConventions"/>).</summary>
        public bool HasReachableType(Type type)
        {
            return IsReachableType(type);
        }

        /// <summary>Returns true if the type belongs to the document graph that <see cref="Conventions"/> apply to.</summary>
        public bool HasDocumentType(Type documentType)
        {
            return documentTypes.Contains(documentType);
        }

        /// <summary>Returns true if a collection with the given name (case-insensitive) is registered.</summary>
        public bool HasCollectionName(string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            return collectionNames.ContainsKey(name.ToLowerInvariant());
        }

        #endregion

        /// <summary>
        /// Registers the conventions and creates the context; later calls return the same instance. The context is remembered
        /// only once it is fully initialized, so a failed call leaves nothing behind and the next one starts over.
        /// Does not wait for the server: collection preparation (<see cref="MongoDbContext.EnsureCollectionsAsync"/>) starts in the background.
        /// </summary>
        public TContext Build(IServiceProvider serviceProvider)
        {
            if (dbContext != null)
                return dbContext;

            var dbContextName = ContextType.FullName!;

            RegisterConventions(dbContextName);

            var constructor = ContextType.GetConstructors(BindingFlags.Instance | BindingFlags.Public).FirstOrDefault()
                ?? throw new InvalidOperationException($"Context {ContextType.FullName} has no public constructor.");

            var constructorParamsInfo = constructor.GetParameters();
            var constructorParams = new object[constructorParamsInfo.Length];
            for (var i = 0; i < constructorParamsInfo.Length; i++)
            {
                var parameter = constructorParamsInfo[i];
                var service = serviceProvider.GetRequiredService(parameter.ParameterType);
                constructorParams[i] = service;
            }

            var context = (TContext)constructor.Invoke(constructorParams);
            context.Initialize(serviceProvider, collections);

            dbContext = context;
            context.StartEnsureCollections();
            return context;
        }
    }
}