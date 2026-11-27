using MongoDB.Bson;

namespace BrandUp.MongoDB.Testing.Internals
{
    /// <summary>A document whose compound index key would span two arrays (server error 171).</summary>
    internal sealed class ParallelArraysException(string message) : InvalidOperationException(message)
    {
        public const int Code = 171;
    }

    /// <summary>Rendered index definition retained by the fake index manager for constraint enforcement.</summary>
    internal sealed class FakeIndexDescriptor
    {
        public required string Name { get; init; }
        public required BsonDocument Keys { get; init; }
        public bool Unique { get; init; }
        public bool Sparse { get; init; }
        public BsonDocument? PartialFilter { get; init; }
        /// <summary>Approximation of a collation with strength Primary/Secondary: string keys compare case-insensitively.</summary>
        public bool CaseInsensitive { get; init; }

        public IEnumerable<string> KeyFields => Keys.Names;

        /// <summary>Whether the document contributes an entry to this index (sparse and partial semantics).</summary>
        public bool Participates(BsonDocument document)
        {
            if (Sparse && !KeyFields.Any(field => BsonValueHelper.ResolveSingle(document, field) != null))
                return false;

            if (PartialFilter != null && !BsonFilterMatcher.Matches(PartialFilter, document))
                return false;

            return true;
        }

        /// <summary>
        /// Index keys the document contributes. Array values are multikey: each element yields its own key,
        /// so a unique index rejects two documents sharing any element. Key fields under the same array take their
        /// values from the same element. Throws <see cref="ParallelArraysException"/> when key fields of an
        /// ascending/descending index run through two different arrays, which the server refuses to index.
        /// </summary>
        public List<BsonValue[]> ExtractKeys(BsonDocument document)
        {
            var fields = KeyFields.Select(field => field.Split('.')).ToArray();
            var fieldValues = new List<BsonValue>[fields.Length];
            var arrayPaths = new string?[fields.Length];
            for (var i = 0; i < fields.Length; i++)
            {
                fieldValues[i] = [];
                CollectKeyValues(document, fields[i], 0, fieldValues[i], ref arrayPaths[i]);
            }

            var distinctArrayPaths = arrayPaths.OfType<string>().Distinct().ToList();
            if (distinctArrayPaths.Count > 1)
            {
                // Text, geospatial and hashed keys follow their own rules.
                if (Keys.Values.All(BsonValueHelper.IsNumeric))
                {
                    var first = Array.IndexOf(arrayPaths, distinctArrayPaths[0]);
                    var second = Array.IndexOf(arrayPaths, distinctArrayPaths[1]);
                    throw new ParallelArraysException($"cannot index parallel arrays [{string.Join('.', fields[second])}] [{string.Join('.', fields[first])}]");
                }
                return Combine(fieldValues);
            }

            if (distinctArrayPaths.Count == 1 && arrayPaths.Count(path => path != null) > 1
                && ResolveArray(document, distinctArrayPaths[0]) is { Count: > 0 } sharedArray)
                return PairByElement(fields, fieldValues, arrayPaths, distinctArrayPaths[0], sharedArray);

            return Combine(fieldValues);
        }

        /// <summary>
        /// Keys of fields sharing one array: the server expands that array once for all of them, so every element
        /// contributes the values of its own sub-fields, combined with the values of the remaining key fields.
        /// </summary>
        static List<BsonValue[]> PairByElement(string[][] fields, List<BsonValue>[] fieldValues, string?[] arrayPaths, string sharedPath, BsonArray sharedArray)
        {
            var depth = sharedPath.Split('.').Length;
            var keys = new List<BsonValue[]>();

            foreach (var element in sharedArray)
            {
                var elementValues = new List<BsonValue>[fields.Length];
                for (var i = 0; i < fields.Length; i++)
                {
                    if (arrayPaths[i] != sharedPath)
                    {
                        elementValues[i] = fieldValues[i];
                    }
                    else if (fields[i].Length == depth)
                    {
                        elementValues[i] = [element];
                    }
                    else if (TryGetPosition(fields[i][depth], out _))
                    {
                        // A positional field reads one element, the same for every element of the expansion.
                        elementValues[i] = fieldValues[i];
                    }
                    else if (element is BsonArray)
                    {
                        elementValues[i] = [BsonNull.Value];
                    }
                    else
                    {
                        elementValues[i] = [];
                        string? ignored = null;
                        CollectKeyValues(element, fields[i], depth, elementValues[i], ref ignored);
                    }
                }

                keys.AddRange(Combine(elementValues));
            }

            return keys;
        }

        static bool TryGetPosition(string segment, out int position)
        {
            position = 0;
            return segment.Length > 0 && segment.All(char.IsAsciiDigit) && int.TryParse(segment, out position);
        }

        static BsonArray? ResolveArray(BsonDocument document, string path)
        {
            BsonValue current = document;
            foreach (var segment in path.Split('.'))
            {
                if (current is not BsonDocument currentDocument || !currentDocument.TryGetValue(segment, out current!))
                    return null;
            }
            return current as BsonArray;
        }

        /// <summary>Every combination of one value per key field, in key field order.</summary>
        static List<BsonValue[]> Combine(IReadOnlyList<List<BsonValue>> fieldValues)
        {
            var keys = new List<BsonValue[]> { Array.Empty<BsonValue>() };
            foreach (var values in fieldValues)
            {
                var expanded = new List<BsonValue[]>(keys.Count * values.Count);
                foreach (var prefix in keys)
                {
                    foreach (var value in values)
                        expanded.Add([.. prefix, value]);
                }
                keys = expanded;
            }
            return keys;
        }

        /// <summary>
        /// Resolves a key path the way the server's key generator does: a missing field indexes as null, also
        /// for every array element lacking the rest of the path, an empty terminal array indexes as undefined,
        /// arrays nested directly in an array are not descended into, and a numeric segment picks one element by
        /// position. <paramref name="arrayPath"/> receives the path of the first array on the key path.
        /// </summary>
        static void CollectKeyValues(BsonValue current, string[] segments, int index, List<BsonValue> values, ref string? arrayPath)
        {
            if (index == segments.Length)
            {
                if (current is BsonArray terminal)
                {
                    arrayPath ??= string.Join('.', segments, 0, index);
                    if (terminal.Count == 0)
                        values.Add(BsonUndefined.Value);
                    else
                        values.AddRange(terminal);
                }
                else
                {
                    values.Add(current);
                }
                return;
            }

            if (current is BsonDocument document)
            {
                if (document.TryGetValue(segments[index], out var next))
                    CollectKeyValues(next, segments, index + 1, values, ref arrayPath);
                else
                    values.Add(BsonNull.Value);
                return;
            }

            if (current is BsonArray array)
            {
                // A numeric segment addresses one element by position; the array still counts for parallel arrays.
                arrayPath ??= string.Join('.', segments, 0, index);
                if (TryGetPosition(segments[index], out var position))
                {
                    if (position < array.Count)
                        CollectKeyValues(array[position], segments, index + 1, values, ref arrayPath);
                    else
                        values.Add(BsonNull.Value);
                    return;
                }

                if (array.Count == 0)
                {
                    values.Add(BsonNull.Value);
                    return;
                }

                foreach (var element in array)
                {
                    if (element is BsonArray)
                        values.Add(BsonNull.Value);
                    else
                        CollectKeyValues(element, segments, index, values, ref arrayPath);
                }
                return;
            }

            values.Add(BsonNull.Value);
        }

        /// <summary>Returns the first key shared by both key sets, or null when they do not collide.</summary>
        public BsonValue[]? FindSharedKey(List<BsonValue[]> left, List<BsonValue[]> right)
        {
            foreach (var leftKey in left)
            {
                if (right.Any(rightKey => KeysEqual(leftKey, rightKey)))
                    return leftKey;
            }
            return null;
        }

        public bool KeysEqual(BsonValue[] left, BsonValue[] right)
        {
            for (var i = 0; i < left.Length; i++)
            {
                if (CaseInsensitive && left[i].BsonType == BsonType.String && right[i].BsonType == BsonType.String)
                {
                    if (!string.Equals(left[i].AsString, right[i].AsString, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                else if (!BsonValueHelper.ValuesEqual(left[i], right[i]))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
