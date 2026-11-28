using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;

namespace Xod.Helpers
{
    /// <summary>
    /// The kind of well-known string comparer stored on a map element (PLAN-099, ISS-216). Only comparers XOD can
    /// recreate from data without loading a type by name are represented.
    /// </summary>
    internal enum StoredComparerKind : byte
    {
        None = 0,
        Ordinal,
        OrdinalIgnoreCase,
        InvariantCulture,
        InvariantCultureIgnoreCase,
        Culture,
    }

    /// <summary>
    /// A map's recorded string comparer, in one owner: inspects a runtime comparer (<see cref="From"/>), writes its
    /// attributes onto a map element (<see cref="WriteTo"/>), reads them back (<see cref="Read"/>), and recreates the
    /// <see cref="StringComparer"/> (<see cref="Resolve(string, Type)"/>). No type name is ever read from or written
    /// to a data file.
    /// </summary>
    internal readonly struct StoredComparer
    {
        internal const string ComparerAttribute = "comparer";
        internal const string CultureAttribute = "culture";
        internal const string OptionsAttribute = "options";

        public static readonly StoredComparer Ordinal = new(StoredComparerKind.Ordinal, null, CompareOptions.None);
        public static readonly StoredComparer OrdinalIgnoreCase = new(StoredComparerKind.OrdinalIgnoreCase, null, CompareOptions.None);
        public static readonly StoredComparer InvariantCulture = new(StoredComparerKind.InvariantCulture, null, CompareOptions.None);
        public static readonly StoredComparer InvariantCultureIgnoreCase = new(StoredComparerKind.InvariantCultureIgnoreCase, null, CompareOptions.None);

        private StoredComparer(StoredComparerKind kind, string culture, CompareOptions options)
        {
            Kind = kind;
            Culture = culture;
            Options = options;
        }

        public StoredComparerKind Kind { get; }
        public string Culture { get; }
        public CompareOptions Options { get; }
        public bool HasValue => Kind != StoredComparerKind.None;

        public static StoredComparer ForCulture(string culture, CompareOptions options) =>
            new(StoredComparerKind.Culture, culture ?? string.Empty, options);

        /// <summary>
        /// Classifies a map's runtime comparer. Default comparers (<see cref="EqualityComparer{T}.Default"/> when
        /// <paramref name="defaultIsEqualityDefault"/> is true, and <see cref="Comparer{T}.Default"/>) and user-defined
        /// comparer classes return <see cref="StoredComparerKind.None"/> so no attribute is written. Note:
        /// <see cref="StringComparer.IsWellKnownOrdinalComparer"/> also returns true for
        /// <see cref="EqualityComparer{T}.Default"/>, so defaults are checked first. Culture comparers whose culture
        /// cannot be recreated via <see cref="CultureInfo.GetCultureInfo(string, bool)"/> with
        /// <c>predefinedOnly: true</c> (such as synthetic BCP-47 cultures or alternate sort IDs) also return
        /// <see cref="StoredComparerKind.None"/> so XOD never writes a row it cannot read back on the same machine.
        /// </summary>
        public static StoredComparer From(object comparer, bool defaultIsEqualityDefault = true)
        {
            if (comparer == null)
                return default;
            if (Equals(comparer, Comparer<string>.Default))
                return default;
            if (defaultIsEqualityDefault && Equals(comparer, EqualityComparer<string>.Default))
                return default;
            if (comparer is not IEqualityComparer<string> eq)
                return default;

            if (StringComparer.IsWellKnownOrdinalComparer(eq, out bool ignoreCase))
                return ignoreCase ? OrdinalIgnoreCase : Ordinal;

            if (StringComparer.IsWellKnownCultureAwareComparer(eq, out CompareInfo compareInfo, out CompareOptions options))
            {
                if (compareInfo.Name.Length == 0)
                {
                    if (options == CompareOptions.None)
                        return InvariantCulture;
                    if (options == CompareOptions.IgnoreCase)
                        return InvariantCultureIgnoreCase;
                }
                if (!CanRecreateCultureComparer(compareInfo.Name, options))
                    return default;
                return ForCulture(compareInfo.Name, options);
            }

            return default;
        }

        private static bool CanRecreateCultureComparer(string cultureName, CompareOptions options)
        {
            try
            {
                CultureInfo ci = CultureInfo.GetCultureInfo(cultureName, predefinedOnly: true);
                if (!string.Equals(ci.CompareInfo.Name, cultureName, StringComparison.OrdinalIgnoreCase))
                    return false;
                _ = StringComparer.Create(ci, options);
                return true;
            }
            catch (Exception ex) when (ex is CultureNotFoundException or ArgumentException)
            {
                return false;
            }
        }

        /// <summary>Writes the comparer's attributes onto a map element, or nothing when <see cref="HasValue"/> is false.</summary>
        public void WriteTo(XElement mapElement)
        {
            switch (Kind)
            {
                case StoredComparerKind.None:
                    return;
                case StoredComparerKind.Ordinal:
                    mapElement.Add(new XAttribute(ComparerAttribute, "Ordinal"));
                    return;
                case StoredComparerKind.OrdinalIgnoreCase:
                    mapElement.Add(new XAttribute(ComparerAttribute, "OrdinalIgnoreCase"));
                    return;
                case StoredComparerKind.InvariantCulture:
                    mapElement.Add(new XAttribute(ComparerAttribute, "InvariantCulture"));
                    return;
                case StoredComparerKind.InvariantCultureIgnoreCase:
                    mapElement.Add(new XAttribute(ComparerAttribute, "InvariantCultureIgnoreCase"));
                    return;
                case StoredComparerKind.Culture:
                    mapElement.Add(
                        new XAttribute(ComparerAttribute, "culture"),
                        new XAttribute(CultureAttribute, Culture ?? string.Empty),
                        new XAttribute(OptionsAttribute, Options.ToString()));
                    return;
            }
        }

        /// <summary>Removes any recorded comparer attributes from a map element so example matching ignores the comparer (ISS-232).</summary>
        public static void RemoveFrom(XElement mapElement)
        {
            if (mapElement == null)
                return;
            mapElement.Attribute(ComparerAttribute)?.Remove();
            mapElement.Attribute(CultureAttribute)?.Remove();
            mapElement.Attribute(OptionsAttribute)?.Remove();
        }

        /// <summary>Reads a recorded comparer from a map element; throws <see cref="DatabaseFileException"/> on unknown, stray, or malformed attributes.</summary>
        public static StoredComparer Read(XElement mapElement, string contextName)
        {
            string kind = mapElement?.Attribute(ComparerAttribute)?.Value;
            string culture = mapElement?.Attribute(CultureAttribute)?.Value;
            string optionsText = mapElement?.Attribute(OptionsAttribute)?.Value;

            if (kind == null)
            {
                if (culture != null || optionsText != null)
                    throw new DatabaseFileException($"Map '{contextName}' records culture/options attributes without a comparer attribute.");
                return default;
            }

            if (kind == "culture")
            {
                if (culture == null)
                    throw new DatabaseFileException($"Map '{contextName}' records comparer=\"culture\" without a culture attribute.");
                if (!TryParseCompareOptions(optionsText, out CompareOptions options))
                    throw new DatabaseFileException($"Map '{contextName}' records invalid CompareOptions '{optionsText ?? "<missing>"}' for culture '{culture}'.");
                return ForCulture(culture, options);
            }

            if (culture != null || optionsText != null)
                throw new DatabaseFileException($"Map '{contextName}' records unexpected culture/options attributes for comparer '{kind}'.");

            return kind switch
            {
                "Ordinal" => Ordinal,
                "OrdinalIgnoreCase" => OrdinalIgnoreCase,
                "InvariantCulture" => InvariantCulture,
                "InvariantCultureIgnoreCase" => InvariantCultureIgnoreCase,
                _ => throw new DatabaseFileException($"Map '{contextName}' records an unknown comparer '{kind}'."),
            };
        }

        /// <summary>
        /// Recreates the <see cref="StringComparer"/> for a string-keyed map, or returns null when no comparer was
        /// recorded. Throws <see cref="DatabaseFileException"/> when a comparer is recorded for non-string keys, when
        /// the culture is unknown or unavailable on this machine (including globalization-invariant mode), or when the
        /// <see cref="CompareOptions"/> flags are invalid.
        /// </summary>
        public StringComparer Resolve(string contextName, Type keyType) =>
            Resolve(contextName, keyType == null || keyType == typeof(string), keyType?.Name ?? "string");

        /// <summary>Resolves the recorded comparer when the caller knows the schema's key type name rather than a CLR type.</summary>
        public StringComparer Resolve(string contextName, bool isStringKey, string keyTypeName)
        {
            if (!HasValue)
                return null;
            if (!isStringKey)
                throw new DatabaseFileException($"Map '{contextName}' records a string comparer ({Describe()}) for non-string keys ({keyTypeName}).");

            switch (Kind)
            {
                case StoredComparerKind.Ordinal:
                    return StringComparer.Ordinal;
                case StoredComparerKind.OrdinalIgnoreCase:
                    return StringComparer.OrdinalIgnoreCase;
                case StoredComparerKind.InvariantCulture:
                    return StringComparer.InvariantCulture;
                case StoredComparerKind.InvariantCultureIgnoreCase:
                    return StringComparer.InvariantCultureIgnoreCase;
                case StoredComparerKind.Culture:
                    CultureInfo ci;
                    try
                    {
                        // predefinedOnly: true refuses synthetic fallback cultures (e.g. "zz-ZZ") as well as missing
                        // cultures in globalization-invariant mode, instead of silently changing how keys compare.
                        ci = CultureInfo.GetCultureInfo(Culture, predefinedOnly: true);
                    }
                    catch (CultureNotFoundException)
                    {
                        throw new DatabaseFileException(
                            $"Map '{contextName}' uses culture '{Culture}', which is not available on this machine.");
                    }
                    try
                    {
                        return StringComparer.Create(ci, Options);
                    }
                    catch (ArgumentException)
                    {
                        throw new DatabaseFileException(
                            $"Map '{contextName}' uses invalid CompareOptions '{Options}' for culture '{Culture}'.");
                    }
                default:
                    return null;
            }
        }

        private string Describe() => Kind == StoredComparerKind.Culture
            ? $"culture '{Culture}' ({Options})"
            : Kind.ToString();

        private static bool TryParseCompareOptions(string text, out CompareOptions result)
        {
            result = CompareOptions.None;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            CompareOptions combined = CompareOptions.None;
            string[] parts = text.Split(',');
            foreach (string raw in parts)
            {
                string part = raw.Trim();
                if (part.Length == 0 || !char.IsLetter(part[0]))
                    return false;
                if (!Enum.TryParse<CompareOptions>(part, ignoreCase: false, out CompareOptions flag))
                    return false;
                if (!Enum.IsDefined(typeof(CompareOptions), flag))
                    return false;
                combined |= flag;
            }
            result = combined;
            return true;
        }
    }
}
