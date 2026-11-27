using MongoDB.Bson;

namespace BrandUp.MongoDB.Testing.Internals
{
    /// <summary>
    /// A rendered find projection, parsed and validated once, applied to BSON documents the way the server does:
    /// inclusion and exclusion of dotted or nested paths, the _id flag and computed fields backed by the
    /// aggregation-expression evaluator. Included fields keep the order of the source document; computed fields follow them.
    /// </summary>
    internal sealed class BsonProjection
    {
        /// <summary>A path below one already projected as a whole.</summary>
        const int PathCollisionBelowLeafCode = 31249;
        /// <summary>A path equal to or above one already projected.</summary>
        const int PathCollisionCode = 31250;
        const int MixedProjectionCode = 31254;
        const int EmptySubProjectionCode = 51270;

        readonly bool isInclusion;
        readonly bool excludeId;
        readonly PathNode included = new();
        readonly PathNode excluded = new();
        readonly List<(string[] Path, BsonValue Expression)> computed = [];

        BsonProjection(BsonDocument projection, string commandName)
        {
            bool? idFlag = null;
            // Included and computed paths together: the server rejects any overlap between them.
            var produced = new PathNode();

            foreach (var (path, value) in Flatten(projection, prefix: null))
            {
                var segments = path.Split('.');
                if (TryGetFlag(value, out var include))
                {
                    if (path == "_id")
                        idFlag = include;
                    else
                    {
                        var collision = (include ? included : excluded).TryAdd(segments);
                        if (collision == 0 && include)
                            collision = produced.TryAdd(segments);
                        if (collision != 0)
                            throw PathCollision(path, collision, commandName);
                    }
                }
                else
                {
                    if (value is BsonDocument { ElementCount: 0 })
                        throw DriverExceptionFactory.CreateCommandException(EmptySubProjectionCode,
                            $"An empty sub-projection is not a valid value. Found empty object at path {path}.", commandName);
                    var collision = produced.TryAdd(segments);
                    if (collision != 0)
                        throw PathCollision(path, collision, commandName);

                    computed.Add((segments, value));
                }
            }

            // An explicit {_id: 1} alone is an inclusion of _id only.
            isInclusion = !included.IsEmpty || computed.Count > 0 || (idFlag == true && excluded.IsEmpty);
            if (isInclusion && !excluded.IsEmpty)
                throw DriverExceptionFactory.CreateCommandException(MixedProjectionCode,
                    "Cannot do exclusion on a field in inclusion projection.", commandName);

            excludeId = idFlag == false;

            // _id is included implicitly unless excluded or already projected through a sub-path or a computed field.
            if (isInclusion && !excludeId && !included.Children.ContainsKey("_id") && !computed.Any(it => it.Path[0] == "_id"))
                included.TryAdd(["_id"]);
        }

        /// <param name="projection">The rendered projection document.</param>
        /// <param name="commandName">The command reported by validation errors (find or findAndModify).</param>
        public static BsonProjection Compile(BsonDocument projection, string commandName)
        {
            return new BsonProjection(projection, commandName);
        }

        public BsonDocument Apply(BsonDocument document)
        {
            if (!isInclusion)
            {
                var remaining = document.DeepClone().AsBsonDocument;
                Exclude(remaining, excluded);
                if (excludeId)
                    remaining.Remove("_id");
                return remaining;
            }

            var projected = Include(document, included);
            foreach (var (path, expression) in computed)
            {
                // A field path to a missing field yields no field at all, as in $project.
                if (expression is BsonString { Value: var reference } && reference.StartsWith('$') && !reference.StartsWith("$$"))
                {
                    BsonValueHelper.ResolvePath(document, reference[1..], out var found);
                    if (!found)
                        continue;
                }

                SetComputed(projected, path, BsonAggregateExpression.Evaluate(expression, document));
            }

            return projected;
        }

        static Exception PathCollision(string path, int code, string commandName)
        {
            return DriverExceptionFactory.CreateCommandException(code, $"Path collision at {path}.", commandName);
        }

        /// <summary>Turns the nested form ({a: {b: 1}}) into dotted paths, keeping operator documents as values.</summary>
        static IEnumerable<(string Path, BsonValue Value)> Flatten(BsonDocument projection, string? prefix)
        {
            foreach (var element in projection)
            {
                if (element.Name.StartsWith('$') || element.Name.EndsWith(".$"))
                    throw new NotSupportedException($"Projection \"{element.Name}\" is not supported by the in-memory fake.");

                var path = prefix == null ? element.Name : prefix + "." + element.Name;

                if (element.Value is BsonDocument nested && nested.ElementCount > 0)
                {
                    var first = nested.GetElement(0).Name;
                    if (first is "$slice" or "$elemMatch" or "$meta")
                        throw new NotSupportedException($"Projection operator \"{first}\" is not supported by the in-memory fake.");

                    if (!first.StartsWith('$'))
                    {
                        foreach (var item in Flatten(nested, path))
                            yield return item;
                        continue;
                    }
                }

                yield return (path, element.Value);
            }
        }

        static bool TryGetFlag(BsonValue value, out bool include)
        {
            if (value.BsonType == BsonType.Boolean)
            {
                include = value.AsBoolean;
                return true;
            }
            if (BsonValueHelper.IsNumeric(value))
            {
                include = value.ToDouble() != 0;
                return true;
            }

            include = false;
            return false;
        }

        static BsonDocument Include(BsonDocument source, PathNode node)
        {
            var result = new BsonDocument();
            foreach (var element in source)
            {
                if (!node.Children.TryGetValue(element.Name, out var child))
                    continue;

                if (child.IsLeaf)
                {
                    result.Add(element.Name, element.Value.DeepClone());
                    continue;
                }

                var value = IncludeNested(element.Value, child);
                if (value != null)
                    result.Add(element.Name, value);
            }
            return result;
        }

        static BsonValue? IncludeNested(BsonValue value, PathNode node)
        {
            if (value is BsonDocument document)
                return Include(document, node);

            if (value is BsonArray array)
            {
                // Scalars are dropped; documents and nested arrays keep only the included sub-paths.
                var result = new BsonArray();
                foreach (var item in array)
                {
                    var projected = IncludeNested(item, node);
                    if (projected != null)
                        result.Add(projected);
                }
                return result;
            }

            return null;
        }

        static void Exclude(BsonValue value, PathNode node)
        {
            if (value is BsonDocument document)
            {
                foreach (var (name, child) in node.Children)
                {
                    if (child.IsLeaf)
                        document.Remove(name);
                    else if (document.TryGetValue(name, out var nested))
                        Exclude(nested, child);
                }
            }
            else if (value is BsonArray array)
            {
                foreach (var item in array)
                    Exclude(item, node);
            }
        }

        static void SetComputed(BsonDocument target, string[] path, BsonValue value)
        {
            var current = target;
            for (var i = 0; i < path.Length - 1; i++)
            {
                if (!current.TryGetValue(path[i], out var next) || next is not BsonDocument nextDocument)
                {
                    nextDocument = new BsonDocument();
                    current[path[i]] = nextDocument;
                }
                current = nextDocument;
            }
            current[path[^1]] = value;
        }

        sealed class PathNode
        {
            public Dictionary<string, PathNode> Children { get; } = [];
            public bool IsLeaf { get; private set; }
            public bool IsEmpty => Children.Count == 0;

            /// <summary>Adds a leaf path; returns 0, or the server's path-collision code when it overlaps a path already added.</summary>
            public int TryAdd(string[] path)
            {
                var node = this;
                foreach (var segment in path)
                {
                    if (node.IsLeaf)
                        return PathCollisionBelowLeafCode;

                    if (!node.Children.TryGetValue(segment, out var child))
                    {
                        child = new PathNode();
                        node.Children.Add(segment, child);
                    }
                    node = child;
                }

                if (!node.IsEmpty || node.IsLeaf)
                    return PathCollisionCode;
                node.IsLeaf = true;
                return 0;
            }
        }
    }
}
