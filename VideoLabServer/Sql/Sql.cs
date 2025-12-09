using Microsoft.Data.SqlClient;
using System.Data;
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VideoLabServer.Sql
{

    using Microsoft.Data.SqlClient;
    using System.Data;
    using System.Collections;
    using System.Reflection;
    using System.Text.Json;
    using System.Text.Json.Nodes;

    public sealed class QueryOptions
    {
        /// <summary>When returning JSON (JsonObject/JsonArray/JsonDocument), use camelCase keys.</summary>
        public bool JsonKeysCamelCase { get; set; } = true;

        /// <summary>Try to parse string columns that look like JSON ("{...}" or "[...]") into JsonNode.</summary>
        public bool ParseJsonTextColumns { get; set; } = false;

        /// <summary>Optional callback invoked when JSON parsing fails (column name provided when available).</summary>
        public Action<Exception, string?>? OnJsonError { get; set; }

        /// <summary>
        /// Serializer options used for JsonDocument creation (when TResult = JsonDocument).
        /// Note: Keys on JsonObject/JsonArray are set explicitly; serializer policy won't rename them.
        /// </summary>
        public JsonSerializerOptions SerializerOptions { get; set; } = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };
    }

    public static class Sql
    {
        /// <summary>
        /// Generic query that returns either a single item or a collection based on TResult:
        /// - Single: TResult is POCO/primitive/Hashtable/JsonObject/JsonNode/JsonDocument
        /// - Many:   TResult is List&lt;T&gt;, T[], IEnumerable&lt;T&gt;, IReadOnlyList&lt;T&gt;, or JsonArray
        /// 
        /// JSON:
        /// - camelCase keys supported via options.JsonKeysCamelCase
        /// - Safe parsing for string columns with JSON via options.ParseJsonTextColumns
        /// - Robust error handling for JsonDocument.Parse and column JSON parsing
        /// </summary>
        public static async Task<TResult?> QueryAsync<TResult>(
            string connectionString,
            string sql,
            Action<SqlCommand>? configure = null,
            QueryOptions? options = null,
            CancellationToken ct = default)
        {
            options ??= new QueryOptions{ JsonKeysCamelCase = true };

            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync(ct);

            using var cmd = new SqlCommand(sql, conn) { CommandType = CommandType.Text };
            configure?.Invoke(cmd);

            var resultType = typeof(TResult);
            bool isArray = resultType.IsArray;
            bool isList = false;
            bool isEnumerable = false;
            bool isJsonArrayResult = resultType == typeof(JsonArray);
            bool isJsonDocumentSingle = resultType == typeof(JsonDocument);

            Type? itemType = null;

            if (isArray)
            {
                itemType = resultType.GetElementType()!;
            }
            else if (resultType.IsGenericType && resultType.GetGenericArguments().Length == 1)
            {
                var genArg = resultType.GetGenericArguments()[0];
                isList = resultType == typeof(List<>).MakeGenericType(genArg);
                isEnumerable = typeof(IEnumerable<>).MakeGenericType(genArg).IsAssignableFrom(resultType)
                            || typeof(IReadOnlyList<>).MakeGenericType(genArg).IsAssignableFrom(resultType);
                if (isList || isEnumerable) itemType = genArg;
            }

            var isMany = isArray || isList || isEnumerable || isJsonArrayResult;

            // ---------- Single item ----------
            if (!isMany)
            {
                bool isJsonObjectSingle = resultType == typeof(JsonObject) || resultType == typeof(JsonNode);

                using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
                if (!await reader.ReadAsync(ct)) return default;

                var ord = BuildOrdinalMap(reader);

                if (isJsonObjectSingle)
                {
                    var obj = MapRowToJsonObject(reader, ord, options);
                    return (TResult?)(object?)obj;
                }

                if (isJsonDocumentSingle)
                {
                    var obj = MapRowToJsonObject(reader, ord, options);
                    try
                    {
                        var text = obj.ToJsonString(options.SerializerOptions);
                        var doc = JsonDocument.Parse(text);
                        return (TResult?)(object?)doc; // Caller should Dispose()
                    }
                    catch (JsonException ex)
                    {
                        options.OnJsonError?.Invoke(ex, null);
                        return default; // or return an empty document if you prefer
                    }
                }

                // POCO / Hashtable / scalar path
                itemType ??= Nullable.GetUnderlyingType(resultType) ?? resultType;
                var item = MapRow(reader, ord, itemType, options);
                return (TResult?)(object?)item;
            }
            // ---------- Many items ----------
            else
            {
                using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                var ord = BuildOrdinalMap(reader);

                if (isJsonArrayResult)
                {
                    var arr = new JsonArray();
                    while (await reader.ReadAsync(ct))
                        arr.Add(MapRowToJsonObject(reader, ord, options));
                    return (TResult?)(object?)arr;
                }

                var listObj = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(itemType!))!;
                while (await reader.ReadAsync(ct))
                    listObj.Add(MapRow(reader, ord, itemType!, options));

                if (isArray)
                {
                    var toArray = typeof(Enumerable).GetMethod(nameof(Enumerable.ToArray))!
                        .MakeGenericMethod(itemType!);
                    var arr = toArray.Invoke(null, new object[] { listObj })!;
                    return (TResult?)arr;
                }

                return (TResult?)listObj; // List<T> assignable to IEnumerable/IReadOnlyList
            }
        }

        // ----- Helpers -----

        private static Dictionary<string, int> BuildOrdinalMap(SqlDataReader reader)
        {
            var ord = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
                ord[reader.GetName(i)] = i;
            return ord;
        }

        private static JsonObject MapRowToJsonObject(SqlDataReader reader, Dictionary<string, int> ord, QueryOptions options)
        {
            var obj = new JsonObject();
            foreach (var kv in ord)
            {
                var key = options.JsonKeysCamelCase ? ToCamelCase(kv.Key) : kv.Key;
                obj[key] = CreateJsonValue(reader, kv.Value, kv.Key, options);
            }
            return obj;
        }

        private static JsonNode? CreateJsonValue(SqlDataReader reader, int ordinal, string? columnName, QueryOptions options)
        {
            if (reader.IsDBNull(ordinal)) return null;

            var val = reader.GetValue(ordinal);

            // Optionally parse JSON text columns safely
            if (options.ParseJsonTextColumns && val is string s)
            {
                var t = s.Trim();
                if ((t.StartsWith("{") && t.EndsWith("}")) || (t.StartsWith("[") && t.EndsWith("]")))
                {
                    try
                    {
                        return JsonNode.Parse(t);
                    }
                    catch (JsonException ex)
                    {
                        // Report & fall back to raw string
                        options.OnJsonError?.Invoke(ex, columnName);
                        return JsonValue.Create(s);
                    }
                }
            }

            switch (val)
            {
                case byte[] bytes:
                    return JsonValue.Create(Convert.ToBase64String(bytes)); // base64 for binaries
                case DateTime dt:
                    {
                        var dto = dt.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(dt, TimeSpan.Zero) : new DateTimeOffset(dt);
                        return JsonValue.Create(dto);
                    }
                case DateTimeOffset dto:
                    return JsonValue.Create(dto);
                case Guid g:
                    return JsonValue.Create(g);
                case decimal d:
                    return JsonValue.Create(d);
                default:
                    return JsonValue.Create(val);
            }
        }

        private static object MapRow(SqlDataReader reader, Dictionary<string, int> ord, Type itemType, QueryOptions options)
        {
            // Hashtable / IDictionary: dump columns into a dictionary (respect camelCase when desired)
            if (itemType == typeof(Hashtable) || typeof(IDictionary).IsAssignableFrom(itemType))
            {
                var ht = (IDictionary)Activator.CreateInstance(itemType)!;
                foreach (var kv in ord)
                {
                    var key = options.JsonKeysCamelCase ? ToCamelCase(kv.Key) : kv.Key;
                    ht[key] = reader.IsDBNull(kv.Value) ? null : reader.GetValue(kv.Value);
                }
                return ht;
            }

            // Primitive / scalar: use the first column
            if (itemType == typeof(string))
                return reader.IsDBNull(0) ? null! : reader.GetString(0);

            if (itemType.IsPrimitive || itemType == typeof(decimal) || itemType == typeof(DateTime)
                || itemType == typeof(DateTimeOffset) || itemType == typeof(Guid))
            {
                var val = reader.IsDBNull(0) ? null : reader.GetValue(0);
                return ConvertTo(val, itemType)!;
            }

            // JSON element type requested for collections: List<JsonObject>/JsonObject[]
            if (itemType == typeof(JsonObject) || itemType == typeof(JsonNode))
            {
                return MapRowToJsonObject(reader, ord, options);
            }

            // POCO: column names -> properties (case-insensitive); property names are not camel-cased
            var obj = Activator.CreateInstance(itemType)!;
            var props = itemType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                .Where(p => p.CanWrite).ToArray();

            foreach (var p in props)
            {
                if (!ord.TryGetValue(p.Name, out var i)) continue;

                if (reader.IsDBNull(i))
                {
                    if (Nullable.GetUnderlyingType(p.PropertyType) != null || !p.PropertyType.IsValueType)
                        p.SetValue(obj, null);
                    continue;
                }

                var val = reader.GetValue(i);
                var targetType = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                var converted = ConvertTo(val, targetType);
                p.SetValue(obj, converted);
            }
            return obj;
        }

        private static object? ConvertTo(object? val, Type targetType)
        {
            if (val == null) return null;

            var srcType = val.GetType();
            if (targetType.IsAssignableFrom(srcType)) return val;

            if (targetType == typeof(Guid))
                return val is Guid g ? g : Guid.Parse(val.ToString()!);

            if (targetType == typeof(DateTimeOffset))
            {
                if (val is DateTime dt) return new DateTimeOffset(dt, TimeSpan.Zero);
                return DateTimeOffset.Parse(val.ToString()!);
            }

            return (val is IConvertible) ? Convert.ChangeType(val, targetType) : val;
        }

        private static string ToCamelCase(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;

            // If already camelCase or starts with non-letter, leave as-is
            if (!char.IsLetter(s[0]) || char.IsLower(s[0])) return s;

            // Simple PascalCase -> camelCase
            return char.ToLowerInvariant(s[0]) + s.Substring(1);
        }
    }


}