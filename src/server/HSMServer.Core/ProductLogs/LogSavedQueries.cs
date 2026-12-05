using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using HSMDatabase.AccessManager.DatabaseEntities.ProductLogs;

namespace HSMServer.Core.ProductLogs
{
    /// <summary>
    /// A saved query of a product type (#2043): a LogsQL query readers of the type's products open from the log catalog
    /// (and the admin page). HSM never runs it on their behalf; the store checks it once when it is saved.
    /// </summary>
    public sealed record LogSavedQuery
    {
        public string Id { get; init; }

        public string Name { get; init; }

        public string Description { get; init; }

        // The query language: "logsql" (the only one of the stores HSM writes to).
        public string Language { get; init; }

        public string Query { get; init; }
    }


    /// <summary>The saved queries of a product type, replaced as a whole; stored in their own row.</summary>
    public sealed record LogTypeQueries(string TypeName, IReadOnlyList<LogSavedQuery> Queries, long Revision)
    {
        public static LogTypeQueries Empty(string typeName) => new(typeName, [], 0);
    }


    /// <summary>
    /// The checks of the saved queries of a product type (#2043) before they are saved: at most <see cref="MaxQueries"/>,
    /// each a LogsQL query of at most 4 KB with no <c>SECRET[</c>, a name that is safe as a path segment and a label
    /// (unique ignoring case), an id given where missing (<c>query-N</c>, as the log-based sensors get <c>sensor-N</c>).
    /// Problems are keyed <c>queries[i].field</c>. Whether the store can run a query is its own check (the dry run).
    /// </summary>
    public static partial class LogSavedQueryValidator
    {
        public const int MaxQueries = 50;
        public const int MaxQueryBytes = 4096;
        public const int MaxNameLength = 64;
        public const int MaxDescriptionLength = 1000;
        public const int MaxIdLength = 64;

        public const string LogsQl = "logsql";


        [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
        private static partial Regex IdRegex();


        /// <summary>
        /// The queries with an id each (query-N where missing) and the language "logsql" where it was left out, checked;
        /// the problems are keyed queries[i].field.
        /// </summary>
        public static IReadOnlyList<LogSavedQuery> Normalize(IReadOnlyList<LogSavedQuery> queries, ProductLogsValidator.Errors errors)
        {
            queries ??= [];

            if (queries.Count > MaxQueries)
            {
                errors.Add("queries", $"At most {MaxQueries} saved queries per product type.");
                return queries;
            }

            var used = new HashSet<string>(queries.Where(q => q?.Id is not null).Select(q => q.Id), StringComparer.Ordinal);
            var next = 1;
            var result = new List<LogSavedQuery>(queries.Count);

            foreach (var query in queries)
            {
                if (query is null)
                {
                    result.Add(null);
                    continue;
                }

                var normalized = query;

                if (normalized.Id is null)
                {
                    string id;
                    while (!used.Add(id = $"query-{next++}")) { }

                    normalized = normalized with { Id = id };
                }

                if (string.IsNullOrEmpty(normalized.Language) || string.Equals(normalized.Language, LogsQl, StringComparison.OrdinalIgnoreCase))
                    normalized = normalized with { Language = LogsQl };

                result.Add(normalized);
            }

            Check(result, errors);
            return result;
        }

        public static void Check(IReadOnlyList<LogSavedQuery> queries, ProductLogsValidator.Errors errors)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < queries.Count; i++)
            {
                var key = $"queries[{i}]";
                var query = queries[i];

                if (query is null)
                {
                    errors.Add(key, "A saved query is required.");
                    continue;
                }

                if (query.Id is null || query.Id.Length > MaxIdLength || !IdRegex().IsMatch(query.Id))
                    errors.Add($"{key}.id", "Letters, digits, '_', '.' and '-', starting with a letter or digit, at most 64.");
                else if (!ids.Add(query.Id))
                    errors.Add($"{key}.id", $"The id '{query.Id}' is used twice.");

                if (CheckName(query.Name) is { } nameProblem)
                    errors.Add($"{key}.name", nameProblem);
                else if (!names.Add(query.Name))
                    errors.Add($"{key}.name", $"The name '{query.Name}' is used twice (names are compared ignoring case).");

                if (query.Description is { } description &&
                    (description.Length > MaxDescriptionLength || description.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t')))
                    errors.Add($"{key}.description", $"At most {MaxDescriptionLength} characters, no control characters.");
                else if (ProductLogsValidator.HasSecretReference(query.Description))
                    errors.Add($"{key}.description", ProductLogsValidator.SecretReferenceProblem);

                if (query.Language != LogsQl)
                    errors.Add($"{key}.language", $"'{LogsQl}': the query language of the log store.");

                if (CheckQuery(query.Query) is { } queryProblem)
                    errors.Add($"{key}.query", queryProblem);
            }
        }

        /// <summary>
        /// A name: 1 to 64 characters, no surrounding spaces, no '/', '\' or control character, not starting with '.'. It is
        /// shown as a label and may be a segment of a path or a file name on the page, so it stays plain text.
        /// </summary>
        public static string CheckName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name != name.Trim())
                return $"1 to {MaxNameLength} characters, no surrounding spaces.";

            if (name.Any(c => c is '/' or '\\' || char.IsControl(c)))
                return "No '/', '\\' or control characters: the name is a label and a path segment.";

            if (name.StartsWith('.'))
                return "A name does not start with '.'.";

            if (ProductLogsValidator.HasSecretReference(name))
                return ProductLogsValidator.SecretReferenceProblem;

            return null;
        }

        /// <summary>A query: not empty, at most 4 KB, no control characters but line breaks and tabs, no <c>SECRET[</c>.</summary>
        public static string CheckQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return "The query is required.";

            if (Encoding.UTF8.GetByteCount(query) > MaxQueryBytes)
                return $"At most {MaxQueryBytes} bytes.";

            if (query.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
                return "No control characters.";

            if (ProductLogsValidator.HasSecretReference(query))
                return ProductLogsValidator.SecretReferenceProblem;

            return null;
        }
    }


    public static class LogSavedQueryEntityMapper
    {
        public static LogTypeQueriesEntity ToEntity(LogTypeQueries queries) => new()
        {
            TypeName = queries.TypeName,
            Revision = queries.Revision,
            Queries = [.. queries.Queries.Select(ToEntity)],
        };

        public static LogSavedQueryEntity ToEntity(LogSavedQuery query) => new()
        {
            Id = query.Id,
            Name = query.Name,
            Description = query.Description,
            Language = query.Language,
            Query = query.Query,
        };

        public static LogTypeQueries FromEntity(LogTypeQueriesEntity entity) =>
            new(entity.TypeName, [.. (entity.Queries ?? []).Where(q => q is not null).Select(FromEntity)], entity.Revision);

        public static LogSavedQuery FromEntity(LogSavedQueryEntity entity) => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            Description = entity.Description,
            Language = entity.Language ?? LogSavedQueryValidator.LogsQl,
            Query = entity.Query,
        };
    }
}
