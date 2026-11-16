using Imobisoft.Search.Models;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;

namespace Imobisoft.Search.Services.Querying;

/// <summary>
/// Turns a rule set plus a term into a concrete <see cref="SearchPlan"/>. This is where the
/// dashboard's configuration stops being data and becomes a query.
/// </summary>
internal sealed class SearchQueryPlanner
{
    /// <summary>Upper bound on the fetch window, so a badly configured profile cannot pull an entire index into memory.</summary>
    private const int AbsoluteMaxFetch = 5000;

    /// <summary>Punctuation a visitor types around words - "ecom?" is a search for ecom.</summary>
    private static readonly char[] WordPunctuation = { '?', '!', '.', ',', ';', ':', '"', '\'', '(', ')', '[', ']' };

    /// <summary>
    /// Question and filler words ignored whenever the search has other words in it. Applied on top
    /// of the profile's own stop words (Matching > Stop Words).
    /// </summary>
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "can", "do", "does", "for", "from",
        "has", "have", "how", "i", "if", "in", "into", "is", "it", "its", "me", "my", "of", "on",
        "or", "our", "so", "than", "that", "the", "their", "them", "then", "there", "these", "they",
        "this", "to", "us", "was", "we", "were", "what", "when", "where", "which", "who", "whom",
        "why", "will", "with", "you", "your",
    };

    /// <summary>Fields used when a profile has named none and the index reports nothing searchable.</summary>
    private static readonly string[] FallbackFields =
    {
        ImobisoftSearchConstants.IndexFields.NodeName,
        ImobisoftSearchConstants.IndexFields.SystemNodeName,
    };

    private readonly IIndexCatalogService _catalog;
    private readonly IIdKeyMap _idKeyMap;

    public SearchQueryPlanner(IIndexCatalogService catalog, IIdKeyMap idKeyMap)
    {
        _catalog = catalog;
        _idKeyMap = idKeyMap;
    }

    public SearchPlan Plan(SearchRuleSet rules, SearchRequest request)
    {
        MatchingRules matching = rules.Matching;
        var notes = new List<string>();

        var term = (request.Term ?? string.Empty).Trim();

        // Browse mode: no term, but the caller asked to run anyway. The plan matches every document
        // the source rules allow, which is what gives a search page its filter counts before a word
        // is typed, and what lets a filter selection alone return results.
        var browse = request.AllowEmptyTerm && term.Length == 0;

        if (term.Length == 0 && !browse)
        {
            return SearchPlan.Blocked(rules, "Empty search term.");
        }

        if (!browse && term.Length < Math.Max(1, matching.MinimumQueryLength))
        {
            return SearchPlan.Blocked(
                rules,
                $"Term is shorter than the {matching.MinimumQueryLength} character minimum.");
        }

        if (!browse && IsBlocked(term, rules.Ranking.BlockedTerms))
        {
            return SearchPlan.Blocked(rules, "Term is on the blocked list.");
        }

        IReadOnlyList<IReadOnlyList<string>> termGroups = BuildTermGroups(term, matching, notes);

        // Phrase: the words exactly as typed - "what" and "is" included, since they are part of the
        // phrase - matched side by side and in order.
        IReadOnlyList<string> phraseWords = (matching.AllTermsMustMatch || matching.DefaultOperator == SearchOperator.Phrase) && !browse
            ? PhraseWordsOf(term)
            : Array.Empty<string>();

        // Browse mode legitimately produces no term groups - there was no term. Only a real
        // search whose every word was a stop word deserves the block.
        if (termGroups.Count == 0 && !browse)
        {
            return SearchPlan.Blocked(rules, "Every word in the term was a stop word.");
        }

        IReadOnlyList<string> indexNames = _catalog.ResolveIndexNames(rules.Sources);

        if (indexNames.Count == 0)
        {
            return SearchPlan.Blocked(rules, "No Examine index matched the profile's index rules.");
        }

        if (rules.Sources.Indexes.Count == 0)
        {
            notes.Add($"No index restriction set, searching all {indexNames.Count} registered indexes.");
        }

        IReadOnlyList<string> cultures = ResolveCultures(rules.Sources, request);
        (IReadOnlySet<int> rootIds, IReadOnlySet<int> excludedIds) = ResolveNodeIds(rules.Sources, notes);

        if (rootIds.Count > 0)
        {
            // Worth saying out loud: the subtree filter runs after the index has handed over its
            // window, so a narrow subtree on a large site may want a bigger "maximum results
            // considered" to fill a page.
            notes.Add(
                $"Restricted to {rootIds.Count} subtree(s). This is applied to the top "
                + $"{rules.Results.MaxResults} matches rather than inside the index query.");
        }

        var indexPlans = new List<IndexQueryPlan>();

        // The include gate: until a profile names at least one document type (or entity type),
        // nothing is searchable - that is what keeps a fresh install from exposing the whole site.
        var typeClause = BuildTypeClause(rules.Sources);

        if (string.IsNullOrEmpty(typeClause))
        {
            return SearchPlan.Blocked(
                rules,
                "Nothing is included yet. Add document types under Sources & Scope to turn search on.");
        }

        foreach (var indexName in indexNames)
        {
            IndexQueryPlan? plan = BuildIndexPlan(indexName, rules, matching, termGroups, phraseWords, cultures, rootIds, browse, typeClause);

            if (plan is not null)
            {
                indexPlans.Add(plan);
            }
            else
            {
                notes.Add($"Skipped index '{indexName}': it exposes no searchable field matching the profile.");
            }
        }

        if (indexPlans.Count == 0)
        {
            return SearchPlan.Blocked(rules, "No index exposed a searchable field matching the profile.");
        }

        return new SearchPlan
        {
            Rules = rules,
            TermGroups = termGroups,
            PhraseWords = phraseWords,
            Indexes = indexPlans,
            RootNodeIds = rootIds,
            ExcludedNodeIds = excludedIds,
            ExcludeDescendants = rules.Sources.ExcludeDescendantsOfExcludedNodes,
            FetchSize = Math.Clamp(rules.Results.MaxResults <= 0 ? 500 : rules.Results.MaxResults, 1, AbsoluteMaxFetch),
            Notes = notes,
        };
    }

    private IndexQueryPlan? BuildIndexPlan(
        string indexName,
        SearchRuleSet rules,
        MatchingRules matching,
        IReadOnlyList<IReadOnlyList<string>> termGroups,
        IReadOnlyList<string> phraseWords,
        IReadOnlyList<string> cultures,
        IReadOnlySet<int> rootIds,
        bool browse,
        string typeClause)
    {
        var available = new HashSet<string>(
            _catalog.GetIndex(indexName)?.Fields.Select(f => f.Name) ?? Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        var resolvedFieldNames = new List<string>();
        var fieldClauses = new List<string>();

        // The operator joins the visitor's words, never the fields. "AND" means every word has to
        // be found - in any of the searchable fields - not that the whole term has to appear in
        // every field at once, which almost no document satisfies and left AND returning nothing.
        var phrase = phraseWords.Count > 0;
        var strict = !phrase && matching.DefaultOperator == SearchOperator.And;

        // Strict: one bucket per word, holding that word's clause for every field.
        var wordClauses = termGroups.Select(_ => new List<string>()).ToList();

        // Phrase: field:"what is ecom" - the words side by side, in order. No prefix or fuzzy
        // expansion: a phrase is asked for exactly.
        var phraseClause = phrase
            ? "\"" + string.Join(" ", phraseWords.Select(LuceneSyntax.EscapeTerm)) + "\""
            : string.Empty;

        if (!browse)
        {
            IReadOnlyList<SearchFieldRule> fieldRules = ResolveFieldRules(indexName, matching);

            foreach (SearchFieldRule rule in fieldRules)
            {
                foreach (var fieldName in ExpandForCultures(rule.Name, cultures, available))
                {
                    // An index that does not carry this field simply does not contribute a clause -
                    // searching several indexes with different shapes has to degrade, not fail.
                    if (available.Count > 0 && !available.Contains(fieldName))
                    {
                        continue;
                    }

                    var escapedField = LuceneSyntax.EscapeFieldName(fieldName);
                    var contributed = false;

                    if (phrase)
                    {
                        fieldClauses.Add(LuceneSyntax.Boost($"{escapedField}:{phraseClause}", rule.Boost));
                        contributed = true;
                    }
                    else if (strict)
                    {
                        for (var i = 0; i < termGroups.Count; i++)
                        {
                            var wordClause = BuildTermClause(new[] { termGroups[i] }, rule.MatchMode, matching);

                            if (string.IsNullOrEmpty(wordClause))
                            {
                                continue;
                            }

                            wordClauses[i].Add(LuceneSyntax.Boost(
                                $"{escapedField}:{LuceneSyntax.Group(wordClause)}",
                                rule.Boost));
                            contributed = true;
                        }
                    }
                    else
                    {
                        var termClause = BuildTermClause(termGroups, rule.MatchMode, matching);

                        if (!string.IsNullOrEmpty(termClause))
                        {
                            fieldClauses.Add(LuceneSyntax.Boost(
                                $"{escapedField}:{LuceneSyntax.Group(termClause)}",
                                rule.Boost));
                            contributed = true;
                        }
                    }

                    if (contributed)
                    {
                        resolvedFieldNames.Add(fieldName);
                    }
                }
            }

            if (strict)
            {
                // Each word: found in any field. Then every word required.
                fieldClauses = wordClauses
                    .Where(c => c.Count > 0)
                    .Select(c => LuceneSyntax.Group(LuceneSyntax.Join(c, "OR")))
                    .ToList();
            }
        }

        if (fieldClauses.Count == 0 && !browse)
        {
            return null;
        }

        var matchOperator = strict ? "AND" : "OR";
        var parts = new List<string>();

        if (browse)
        {
            // Everything the include rules allow. The gate in Plan() guarantees this is non-empty,
            // so browse listings respect exactly the same document-type scoping as search.
            parts.Add(LuceneSyntax.Require(typeClause));
        }
        else
        {
            parts.Add(LuceneSyntax.Require(LuceneSyntax.Join(fieldClauses, matchOperator)));
            parts.Add(LuceneSyntax.Require(typeClause));
        }

        var excludedTypes = rules.Sources.ExcludeContentTypes
            .Concat(rules.Sources.ExcludeMediaTypes)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (excludedTypes.Count > 0)
        {
            parts.Add(LuceneSyntax.Prohibit(
                LuceneSyntax.FieldIn(ImobisoftSearchConstants.IndexFields.NodeTypeAlias, excludedTypes)));
        }

        // Subtree restriction is deliberately not expressed in the query. Umbraco indexes both
        // __Path and path as raw fields - stored but not analysed - so a Lucene clause against them
        // matches nothing at all. The check happens in memory against the returned document instead,
        // where the path is unambiguous.

        return new IndexQueryPlan
        {
            IndexName = indexName,
            Query = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))),
            Fields = resolvedFieldNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>
    /// Builds the clause that limits which kinds of document can match. Document type and media type
    /// restrictions have to be scoped to their own index type, otherwise excluding a document type
    /// would silently exclude every media item too.
    /// </summary>
    private static string BuildTypeClause(SourceRules sources)
    {
        // Include means include. A type appears in results because it was ticked on the Sources
        // tab, and for no other reason - so an empty include list matches nothing rather than
        // everything.
        //
        // This is the one thing about the Sources tab that has to be unambiguous, because the two
        // readings look identical until a search runs: "I have not narrowed this yet, so show me
        // everything" and "I have not included anything yet, so show me nothing". Reading it the
        // first way meant a profile whose panel said "All Document Types Hidden" returned every
        // document type on the site, which is the worse of the two mistakes by a distance - a
        // profile built to expose three page types quietly exposed all of them.
        //
        // Members are the exception and keep their entity-type switch: there is no per-type list
        // for them to be included through, so the switch is the only thing that could say yes.
        bool IndexTypesContains(string indexType)
            => sources.IndexTypes.Any(x => x.Equals(indexType, StringComparison.OrdinalIgnoreCase));

        var clauses = new List<string>();

        if (sources.IncludeContentTypes.Count > 0)
        {
            clauses.Add(Branch(ImobisoftSearchConstants.IndexTypes.Content, sources.IncludeContentTypes));
        }

        if (sources.IncludeMediaTypes.Count > 0)
        {
            clauses.Add(Branch(ImobisoftSearchConstants.IndexTypes.Media, sources.IncludeMediaTypes));
        }

        if (IndexTypesContains(ImobisoftSearchConstants.IndexTypes.Member))
        {
            clauses.Add(LuceneSyntax.FieldIn(
                ImobisoftSearchConstants.IndexFields.IndexType,
                new[] { ImobisoftSearchConstants.IndexTypes.Member }));
        }

        return LuceneSyntax.Join(clauses, "OR");
    }

    /// <summary>
    /// One index type, restricted to the aliases that were ticked for it.
    /// <para>
    /// Scoped to its own index type rather than applied across the query, because a document type
    /// alias and a media type alias live in the same index field - without the scope, including
    /// three page types would exclude every media item as a side effect.
    /// </para>
    /// </summary>
    private static string Branch(string indexType, IList<string> aliases)
        => LuceneSyntax.Join(
            new[]
            {
                LuceneSyntax.FieldIn(ImobisoftSearchConstants.IndexFields.IndexType, new[] { indexType }),
                LuceneSyntax.FieldIn(ImobisoftSearchConstants.IndexFields.NodeTypeAlias, aliases),
            },
            "AND");

    /// <summary>
    /// Builds the term half of a field clause: one bracketed group per word, each holding the word
    /// and any synonyms, joined by AND when every word must match and OR otherwise.
    /// </summary>
    private static string BuildTermClause(
        IReadOnlyList<IReadOnlyList<string>> termGroups,
        FieldMatchMode mode,
        MatchingRules matching)
    {
        var groupClauses = new List<string>();

        foreach (IReadOnlyList<string> group in termGroups)
        {
            var variants = group
                // A multi-word synonym ("cacao beans") is a phrase. Sent as loose words it would match
                // any page mentioning "beans".
                .Select(word => word.Trim().Contains(' ')
                    ? "\"" + string.Join(" ", word.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(LuceneSyntax.EscapeTerm)) + "\""
                    : LuceneSyntax.ApplyMatchMode(LuceneSyntax.EscapeTerm(word), mode, matching.Fuzziness))
                .Where(v => !string.IsNullOrEmpty(v))
                .ToList();

            if (variants.Count > 0)
            {
                groupClauses.Add(string.Join(" OR ", variants));
            }
        }

        return LuceneSyntax.Join(groupClauses, matching.AllTermsMustMatch ? "AND" : "OR");
    }

    /// <summary>
    /// Works out which fields to search. A profile that names none gets whatever the index reports as
    /// searchable, with the node name weighted up - a title match should always beat a body match.
    /// </summary>
    private IReadOnlyList<SearchFieldRule> ResolveFieldRules(string indexName, MatchingRules matching)
    {
        var configured = matching.Fields.Where(f => f.Enabled && !string.IsNullOrWhiteSpace(f.Name)).ToList();

        if (configured.Count > 0)
        {
            return configured;
        }

        IReadOnlyList<IndexFieldInfo> discovered = _catalog.GetSearchableFields(indexName);

        if (discovered.Count == 0)
        {
            return FallbackFields
                .Select(name => new SearchFieldRule { Name = name, Boost = 1f, MatchMode = FieldMatchMode.Prefix })
                .ToList();
        }

        return discovered
            .Select(field => new SearchFieldRule
            {
                Name = field.Name,
                Boost = IsNameField(field.Name)
                    ? 10f
                    : IsTitleLikeField(field.Name) ? 5f : 1f,
                MatchMode = FieldMatchMode.Prefix,
            })
            .ToList();
    }

    private static bool IsNameField(string name)
        => name.Equals(ImobisoftSearchConstants.IndexFields.NodeName, StringComparison.OrdinalIgnoreCase)
           || name.Equals(ImobisoftSearchConstants.IndexFields.SystemNodeName, StringComparison.OrdinalIgnoreCase)
           || name.StartsWith(ImobisoftSearchConstants.IndexFields.NodeName + "_", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Title-shaped property aliases ("pageTitle", "articleTitle", "heading", ...) carry the page's
    /// self-declared subject, so a match there deserves to outrank the same word buried in body
    /// copy - even before a site tunes weightings by hand.
    /// </summary>
    private static bool IsTitleLikeField(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        return name.EndsWith("title", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("heading", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith("headline", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Umbraco stores variant content as one document with culture-suffixed field names, so
    /// restricting to a culture means searching different fields rather than adding a filter. A field
    /// with no culture-specific twin is invariant and is searched as-is.
    /// </summary>
    private static IEnumerable<string> ExpandForCultures(
        string fieldName,
        IReadOnlyList<string> cultures,
        IReadOnlySet<string> available)
    {
        if (cultures.Count == 0 || fieldName.StartsWith("__", StringComparison.Ordinal))
        {
            yield return fieldName;
            yield break;
        }

        var matched = false;

        foreach (var culture in cultures)
        {
            var variant = $"{fieldName}_{culture.ToLowerInvariant()}";

            if (available.Contains(variant))
            {
                matched = true;
                yield return variant;
            }
        }

        if (!matched)
        {
            yield return fieldName;
        }
    }

    private static IReadOnlyList<string> ResolveCultures(SourceRules sources, SearchRequest request)
        => request.Cultures.Count > 0
            ? request.Cultures.Where(c => !string.IsNullOrWhiteSpace(c)).ToList()
            : sources.Cultures.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();

    /// <summary>
    /// Resolves the GUIDs an editor picked in the dashboard to the integer node ids the index holds.
    /// A key that no longer resolves is dropped and noted rather than failing the search.
    /// </summary>
    private (IReadOnlySet<int> RootIds, IReadOnlySet<int> ExcludedIds) ResolveNodeIds(SourceRules sources, List<string> notes)
    {
        var rootIds = new HashSet<int>();
        var excludedIds = new HashSet<int>();

        foreach (Guid key in sources.RootNodeKeys)
        {
            if (TryResolveId(key, out var id))
            {
                rootIds.Add(id);
            }
            else
            {
                notes.Add($"Root node {key} no longer exists and was ignored.");
            }
        }

        foreach (Guid key in sources.ExcludedNodeKeys)
        {
            if (TryResolveId(key, out var id))
            {
                excludedIds.Add(id);
            }
            else
            {
                notes.Add($"Excluded node {key} no longer exists and was ignored.");
            }
        }

        return (rootIds, excludedIds);
    }

    private bool TryResolveId(Guid key, out int id)
    {
        foreach (UmbracoObjectTypes objectType in new[] { UmbracoObjectTypes.Document, UmbracoObjectTypes.Media })
        {
            Attempt<int> attempt = _idKeyMap.GetIdForKey(key, objectType);

            if (attempt.Success)
            {
                id = attempt.Result;
                return true;
            }
        }

        id = 0;
        return false;
    }

    private static bool IsBlocked(string term, IList<string> blockedTerms)
        => blockedTerms.Any(blocked =>
            !string.IsNullOrWhiteSpace(blocked)
            && term.Equals(blocked.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Splits the term into words, drops stop words, and expands each surviving word with its
    /// synonyms. Each returned group is one word plus its alternatives.
    /// </summary>
    /// <summary>
    /// The words of a phrase search, exactly as typed and in order. Only surrounding punctuation is
    /// removed - "what is ecom?" is the phrase "what is ecom". Nothing else is dropped, because
    /// every word is part of the phrase.
    /// </summary>
    private static IReadOnlyList<string> PhraseWordsOf(string term)
        => term
            .Trim('"', '\'')
            .Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim(WordPunctuation))
            .Where(w => w.Length > 0)
            .ToList();

    /// <summary>
    /// The synonyms for a word, whatever case it was typed in. Keys are saved lower-case, and a
    /// profile read back from the database loses the dictionary's case-insensitive comparer - so a
    /// plain lookup missed "Cocoa" against a "cocoa" group.
    /// </summary>
    private static IList<string>? FindSynonyms(IDictionary<string, IList<string>> synonyms, string word)
    {
        if (synonyms.Count == 0)
        {
            return null;
        }

        if (synonyms.TryGetValue(word, out IList<string>? exact))
        {
            return exact;
        }

        foreach (KeyValuePair<string, IList<string>> group in synonyms)
        {
            if (string.Equals(group.Key.Trim(), word, StringComparison.OrdinalIgnoreCase))
            {
                return group.Value;
            }
        }

        return null;
    }

    private static IReadOnlyList<IReadOnlyList<string>> BuildTermGroups(
        string term,
        MatchingRules matching,
        List<string> notes)
    {
        var stopWords = new HashSet<string>(
            matching.StopWords.Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var words = term
            .Split(new[] { ' ', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim(WordPunctuation))
            .Where(w => w.Length > 0 && !stopWords.Contains(w))
            .ToList();

        if (stopWords.Count > 0 && words.Count == 0)
        {
            notes.Add("Every word was a stop word.");
        }

        // "what is ecom" is a question about ecom. The question words carry no meaning of their
        // own, and searched for they do harm: the index usually drops them, so the only way left
        // to satisfy them is a prefix ("is" -> issued, island), which drags in unrelated results
        // and, under AND, makes them required. Ignored only when something else is left - a search
        // made of nothing but common words is still run as typed.
        var meaningful = words.Where(w => !CommonWords.Contains(w)).ToList();

        if (meaningful.Count > 0 && meaningful.Count < words.Count)
        {
            notes.Add("Ignored common words: " + string.Join(", ", words.Except(meaningful, StringComparer.OrdinalIgnoreCase)) + ".");
            words = meaningful;
        }

        var groups = new List<IReadOnlyList<string>>();

        foreach (var word in words)
        {
            var variants = new List<string> { word };

            if (FindSynonyms(matching.Synonyms, word) is { } synonyms)
            {
                variants.AddRange(synonyms.Where(s => !string.IsNullOrWhiteSpace(s)));
                notes.Add($"Expanded '{word}' with {synonyms.Count} synonym(s).");
            }

            groups.Add(variants);
        }

        return groups;
    }
}
