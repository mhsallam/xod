using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Xod.Helpers
{
    public static class ValueHelper
    {
        private static readonly ConcurrentDictionary<Type, Func<object>> FactoryCache = new();
        private static long _codeCounter = BitConverter.ToInt64(Guid.NewGuid().ToByteArray(), 0) & 0x0000_000F_FFFF_FFFFL;

        /// <summary>
        /// A new <typeparamref name="T"/> with each scalar property's <c>[DefaultValue]</c> set. A helper only: XOD's
        /// storage doesn't read <c>[DefaultValue]</c> (ISS-118); a row that leaves a property out reads what a new
        /// instance holds, so a property's initializer is how it gets a default.
        /// </summary>
        public static T Default<T>() => (T)Default(typeof(T));

        public static Func<object> GetFactory(Type type)
        {
            if (type == null) return null;
            if (type == typeof(string)) return static () => string.Empty;

            return FactoryCache.GetOrAdd(type, static t =>
            {
                var ctor = t.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (ctor != null && !t.IsValueType)
                {
                    try
                    {
                        var newExpr = Expression.New(ctor);
                        return Expression.Lambda<Func<object>>(newExpr).Compile();
                    }
                    catch
                    {
                        return () => ctor.Invoke(null);
                    }
                }
                if (t.IsValueType)
                {
                    return () => Activator.CreateInstance(t);
                }
                return () => RuntimeHelpers.GetUninitializedObject(t);
            });
        }

        public static object CreateInstance(Type type)
        {
            if (type == null) return null;
            if (type == typeof(string)) return string.Empty;
            return GetFactory(type)();
        }

        /// <summary>A new instance of <paramref name="type"/> with each scalar property's <c>[DefaultValue]</c> set; see
        /// <see cref="Default{T}"/>.</summary>
        public static object Default(Type type)
        {
            object item = CreateInstance(type);
            var props = from row in type.GetProperties()
                        where (IsScalarType(row.PropertyType)) &&
                              row.GetCustomAttribute<DefaultValueAttribute>(false) != null &&
                              row.CanWrite
                        select new
                        {
                            Property = row,
                            DefaultValue = row.GetCustomAttribute<DefaultValueAttribute>(false).Value
                        };

            foreach (var prop in props)
            {
                prop.Property.SetValue(item, prop.DefaultValue, null);
            }
            return item;
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, object> DefaultValueCache = new();

        public static object DefaultOf(Type type)
        {
            if (type == null) return null;
            if (type == typeof(string)) return "";
            if (!type.IsValueType) return null;
            return DefaultValueCache.GetOrAdd(type, static t => Activator.CreateInstance(t));
        }

        /// <summary>
        /// The one rule for a value that is no value (ISS-188, ISS-199): null, or the default of
        /// <paramref name="type"/> (<see cref="DefaultOf"/>: <c>0</c>, <c>false</c>, <c>0.00m</c>, <c>-0.0</c>, an empty
        /// <c>Guid</c>, the empty string; a nullable type's default is null, so its <c>0</c> is a value). A key part, a
        /// property an example sets, an autonumber left unset and a relation's key all take it. It was written in each of
        /// those places, and a fix to one wouldn't have reached the others.
        /// </summary>
        internal static bool IsNoValue(object value, Type type) =>
            value == null || value.Equals(DefaultOf(type));

        /// <summary>
        /// Whether <paramref name="item"/> sets <paramref name="prop"/>: <see cref="IsNoValue"/> for the property's value,
        /// read through its typed getter where it has one, which doesn't box. Each typed case is that rule for its type
        /// (XodNoValueRuleTests checks they agree).
        /// </summary>
        internal static bool SetsValue(PropertyInfoItem prop, object item)
        {
            switch (prop.ScalarKind)
            {
                case ScalarPropertyKind.Int32 when prop.IntGetter != null:
                    return prop.IntGetter(item) != 0;
                case ScalarPropertyKind.Int64 when prop.LongGetter != null:
                    return prop.LongGetter(item) != 0L;
                case ScalarPropertyKind.Decimal when prop.DecimalGetter != null:
                    return prop.DecimalGetter(item) != 0m;
                case ScalarPropertyKind.Double when prop.DoubleGetter != null:
                    return prop.DoubleGetter(item) != 0.0;
                case ScalarPropertyKind.Boolean when prop.BoolGetter != null:
                    return prop.BoolGetter(item);
                case ScalarPropertyKind.String when prop.StringGetter != null:
                    return !string.IsNullOrEmpty(prop.StringGetter(item));
                case ScalarPropertyKind.Guid when prop.GuidGetter != null:
                    return prop.GuidGetter(item) != Guid.Empty;
                default:
                    return !IsNoValue(prop.GetValue(item), prop.PropertyType);
            }
        }

        /// <summary>
        /// The scalars the format stores, and their nullable forms (PLAN-046 section 7.5): every reader, writer and index
        /// key knows these. Any other value type was taken too, written as its text and read back as its default
        /// (ISS-142); a property of one is now refused when its type loads (<see cref="UnstorableValueType"/>).
        /// </summary>
        public static bool IsScalarType(Type type)
        {
            if (type == null) return false;
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            return (underlying.IsPrimitive && underlying != typeof(IntPtr) && underlying != typeof(UIntPtr))
                || underlying.IsEnum
                || underlying == typeof(string)
                || underlying == typeof(decimal)
                || underlying == typeof(DateTime)
                || underlying == typeof(DateTimeOffset)
                || underlying == typeof(DateOnly)
                || underlying == typeof(TimeOnly)
                || underlying == typeof(TimeSpan)
                || underlying == typeof(Guid);
        }

        /// <summary>
        /// The value type in a property of <paramref name="type"/> that the writer would store as nothing, or as text no
        /// reader gives back (ISS-142); null when there is none. It follows the writer's branches (XmlEngine.WriteProperty):
        /// a struct outside <see cref="IsScalarType"/>, a collection struct too (an ImmutableArray); an array's elements; a
        /// map's keys and values, written as text (by the IDictionary&lt;K, V&gt; or IReadOnlyDictionary&lt;K, V&gt; it is or
        /// implements, <see cref="MapArguments"/>); a generic
        /// collection's first type argument, its items. A class is no value: its own properties are checked when it loads.
        /// </summary>
        internal static Type UnstorableValueType(Type type)
        {
            if (type == null) return null;
            Type underlying = Nullable.GetUnderlyingType(type) ?? type;
            if (IsScalarType(underlying))
                return null;
            if (underlying.IsValueType)
                return underlying;
            if (underlying.IsArray)
                return UnstorableValueType(underlying.GetElementType());
            if (IsMapType(underlying))
                return MapArguments(underlying)?.Select(UnstorableValueType).FirstOrDefault(t => t != null);
            if (underlying.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(underlying))
                return UnstorableValueType(underlying.GetGenericArguments().FirstOrDefault());
            return null;
        }

        /// <summary>
        /// The collection in a property of <paramref name="type"/> that a read can't give back (ISS-184); null when there
        /// is none. A read makes a <c>List&lt;T&gt;</c>, or an array for an array property, so a collection is an array,
        /// a map, or a type a <c>List&lt;T&gt;</c> can be assigned to (<c>List&lt;T&gt;</c>, <c>IList&lt;T&gt;</c>,
        /// <c>ICollection&lt;T&gt;</c>, <c>IEnumerable&lt;T&gt;</c>, <c>IReadOnlyList&lt;T&gt;</c>,
        /// <c>IReadOnlyCollection&lt;T&gt;</c>), and so are its items. A collection class that isn't generic itself was
        /// stored as a class and read back empty; any other was stored, and its read threw.
        /// </summary>
        internal static Type UnreadableCollection(Type type)
        {
            if (type == null || type == typeof(string) || IsScalarType(type) || type == typeof(object))
                return null;
            if (type.IsArray)
                return UnreadableCollection(type.GetElementType());
            // A map's entries are stored as text and read back by its key and value types (ParseScalar), so each is a
            // value text gives back (ISS-220: an object, a class or an interface there read back null, a key as null,
            // which threw at every read of the row). A map that names no types (a Hashtable) reads them as strings.
            if (IsMapType(type))
                return MapMakerOf(type) == null || MapArguments(type) is Type[] named && !named.All(IsScalarType) ? type : null;
            if (!typeof(System.Collections.IEnumerable).IsAssignableFrom(type))
                return null;
            if (!type.IsGenericType || type.GetGenericArguments().Length != 1)
                return type;
            Type item = type.GetGenericArguments()[0];
            if (!type.IsAssignableFrom(typeof(List<>).MakeGenericType(item)))
                return type;
            return UnreadableCollection(item);
        }

        /// <summary>
        /// The collection an <c>object</c> property holds, which no read gives back (ISS-201); null for a value that is no
        /// collection (a scalar, a string, a class). A read takes a stored collection's item type from the property's
        /// declared type (XmlEngine.StoredItemType), and <c>object</c> names none, so a list, an array or a set read back
        /// null; a map was written as a list of its pairs and read back null too.
        /// </summary>
        internal static Type CollectionInObject(Type held) =>
            held != typeof(string) && !IsScalarType(held) && typeof(System.Collections.IEnumerable).IsAssignableFrom(held) ? held : null;

        /// <summary>
        /// Whether a value of type <paramref name="held"/> may be written where an <c>object</c> is declared, an item of a
        /// list of <c>object</c> or an <c>object</c> property: an object of a class, which is written as a row of its own
        /// type, by its public properties, and read back by the type its page holds. Not a value of any value type (a
        /// number, a struct: it read back as its default, or null), not a string (read back as a bare <c>object</c>,
        /// ISS-218, or threw, ISS-219), not a collection (<see cref="CollectionInObject"/>, ISS-217, ISS-201). A class
        /// whose state isn't in its public settable properties reads back without it (ISS-222). An <c>object</c>
        /// property whose <c>[GenericTypeProperty]</c> names a type holds a value of that type instead.
        /// </summary>
        internal static bool ReadsBackFromObject(Type held) =>
            !held.IsValueType && held != typeof(string) && CollectionInObject(held) == null;

        /// <summary>
        /// A map, which the writer stores as entries (PropertyTypeCategory.Dictionary): the one test. The non-generic
        /// <c>IDictionary</c> (a <c>Hashtable</c>, every <c>Dictionary&lt;,&gt;</c>), or a type that is or implements
        /// <c>IDictionary&lt;K, V&gt;</c> or <c>IReadOnlyDictionary&lt;K, V&gt;</c> (ISS-128: a property declared as either
        /// interface counted as a list of its first type argument, stored each pair as text and threw on reading it).
        /// </summary>
        internal static bool IsMapType(Type type) =>
            typeof(System.Collections.IDictionary).IsAssignableFrom(type) || MapArguments(type) != null;

        /// <summary>
        /// The key and value types a map names, by the <c>IDictionary&lt;K, V&gt;</c> or
        /// <c>IReadOnlyDictionary&lt;K, V&gt;</c> it is or implements; null for one that names none (a <c>Hashtable</c>,
        /// whose keys and values are read as strings). Every reader and writer of a map's types asks here.
        /// </summary>
        internal static Type[] MapArguments(Type type) => MapArgumentsByType.GetValue(type, static t =>
        {
            static bool IsMapInterface(Type i) =>
                i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>));
            Type map = IsMapInterface(t) ? t : t.GetInterfaces().FirstOrDefault(IsMapInterface);
            return new System.Runtime.CompilerServices.StrongBox<Type[]>(map?.GetGenericArguments());
        }).Value;

        // Asked for each collection value SQL converts (GetInterfaces makes an array at each call). Weak, so a type of
        // an assembly that unloads isn't held.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, System.Runtime.CompilerServices.StrongBox<Type[]>> MapArgumentsByType = new();

        /// <summary>
        /// The map a read of a property of <paramref name="type"/> gives back, holding <paramref name="entries"/> and
        /// using <paramref name="comparer"/> when one was recorded (PLAN-099, ISS-216): the one maker, for the row
        /// reader and for SQL putting a column into a class. Refused at registration where there is none
        /// (<see cref="UnreadableCollection"/>).
        /// </summary>
        internal static object MakeMap(Type type, IEnumerable<KeyValuePair<object, object>> entries, StoredComparer comparer = default, string contextName = null) =>
            (MapMakerOf(type) ?? throw new InvalidOperationException("XOD can't make a " + type.Name + "."))(entries, comparer, contextName);

        /// <summary>
        /// How a map of <paramref name="type"/> is made, cached per type (weakly: a type of an assembly that unloads isn't
        /// held); null where it can't be (ISS-213, ISS-216):
        /// <list type="number">
        /// <item>a <c>SortedDictionary&lt;string, V&gt;</c>, <c>SortedList&lt;string, V&gt;</c> or <c>SortedList</c>, by its
        /// constructor taking a comparer: the recorded comparer when stored, otherwise the ordinal one (TASK-110);</item>
        /// <item>the type itself, made empty and filled as an <c>IDictionary</c>, using its public comparer constructor
        /// when a comparer was recorded and it has one;</item>
        /// <item>a <c>Dictionary&lt;K, V&gt;</c> of its types, where the property can hold one (an interface), built with
        /// the recorded comparer when stored;</item>
        /// <item>from a filled <c>Dictionary&lt;K, V&gt;</c>, by the type's public constructor taking its entries (and
        /// comparer when recorded and the type has that overload): <c>ReadOnlyDictionary&lt;K, V&gt;</c> or a user's
        /// map class. A parameter that only accepts one (an <c>object</c>, an <c>IEnumerable</c>) takes something else;</item>
        /// <item>from a filled <c>Dictionary&lt;K, V&gt;</c>, by a factory: <c>ImmutableDictionary&lt;K, V&gt;</c> (also for
        /// <c>IImmutableDictionary&lt;K, V&gt;</c>), <c>ImmutableSortedDictionary&lt;K, V&gt;</c>,
        /// <c>FrozenDictionary&lt;K, V&gt;</c>, passing the recorded comparer when stored.</item>
        /// </list>
        /// </summary>
        private static Func<IEnumerable<KeyValuePair<object, object>>, StoredComparer, string, object> MapMakerOf(Type type) =>
            MapMakersByType.GetValue(type, static t =>
                new System.Runtime.CompilerServices.StrongBox<Func<IEnumerable<KeyValuePair<object, object>>, StoredComparer, string, object>>(BuildMapMaker(t))).Value;

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type,
            System.Runtime.CompilerServices.StrongBox<Func<IEnumerable<KeyValuePair<object, object>>, StoredComparer, string, object>>> MapMakersByType = new();

        private static readonly Type[] StringComparerParameterTypes =
        {
            typeof(IEqualityComparer<string>),
            typeof(IComparer<string>),
            typeof(StringComparer),
            typeof(System.Collections.IEqualityComparer),
            typeof(System.Collections.IComparer),
        };

        private static Func<IEnumerable<KeyValuePair<object, object>>, StoredComparer, string, object> BuildMapMaker(Type type)
        {
            Type[] named = MapArguments(type);
            Type[] args = named ?? new[] { typeof(string), typeof(string) };
            Type keyType = args[0];

            StringComparer Resolve(StoredComparer stored, string contextName) =>
                stored.HasValue ? stored.Resolve(contextName ?? type.Name, keyType) : null;

            Type dictionary = typeof(Dictionary<,>).MakeGenericType(args);
            ConstructorInfo dictWithComparer = keyType == typeof(string)
                ? dictionary.GetConstructor(new[] { typeof(IEqualityComparer<string>) })
                : null;
            System.Collections.IDictionary Filled(IEnumerable<KeyValuePair<object, object>> entries, StringComparer cmp)
            {
                var d = cmp != null && dictWithComparer != null
                    ? (System.Collections.IDictionary)dictWithComparer.Invoke(new object[] { cmp })
                    : (System.Collections.IDictionary)Activator.CreateInstance(dictionary);
                return FillMap(d, entries);
            }

            // .NET's sorted maps with string keys use the recorded comparer when stored, otherwise the ordinal one
            // (ISS-216, TASK-110: keys distinct under any comparer stay distinct on read).
            if (OrdinalSortedMapOf(type) is ConstructorInfo sorting)
                return (entries, stored, contextName) =>
                {
                    StringComparer cmp = Resolve(stored, contextName) ?? StringComparer.Ordinal;
                    return FillMap((System.Collections.IDictionary)sorting.Invoke(new object[] { cmp }), entries);
                };

            if (!type.IsAbstract && !type.IsInterface && type.GetConstructor(Type.EmptyTypes) != null &&
                typeof(System.Collections.IDictionary).IsAssignableFrom(type))
            {
                ConstructorInfo comparerCtor = keyType == typeof(string) ? ComparerConstructorOf(type) : null;
                return (entries, stored, contextName) =>
                {
                    StringComparer cmp = Resolve(stored, contextName);
                    var map = cmp != null && comparerCtor != null
                        ? (System.Collections.IDictionary)comparerCtor.Invoke(new object[] { cmp })
                        : (System.Collections.IDictionary)CreateInstance(type);
                    return FillMap(map, entries);
                };
            }

            if (type.IsAssignableFrom(dictionary))
                return (entries, stored, contextName) => Filled(entries, Resolve(stored, contextName));
            if (named == null)
                return null;

            if (!type.IsAbstract && !type.IsInterface)
            {
                Type[] entriesTypes =
                {
                    dictionary,
                    typeof(IDictionary<,>).MakeGenericType(args),
                    typeof(IReadOnlyDictionary<,>).MakeGenericType(args),
                    typeof(IEnumerable<>).MakeGenericType(typeof(KeyValuePair<,>).MakeGenericType(args)),
                };
                var oneArg = type.GetConstructors().FirstOrDefault(c =>
                {
                    var parameters = c.GetParameters();
                    return parameters.Length == 1 && entriesTypes.Contains(parameters[0].ParameterType);
                });
                var twoArg = keyType == typeof(string) ? EntriesAndComparerConstructorOf(type, entriesTypes) : null;
                if (oneArg != null)
                {
                    return (entries, stored, contextName) =>
                    {
                        StringComparer cmp = Resolve(stored, contextName);
                        var source = Filled(entries, cmp);
                        if (cmp != null && twoArg != null)
                            return twoArg.Invoke(new object[] { source, cmp });
                        return oneArg.Invoke(new object[] { source });
                    };
                }
                if (twoArg != null && twoArg.GetParameters()[1].HasDefaultValue)
                {
                    object defaultComparerArg = twoArg.GetParameters()[1].DefaultValue;
                    return (entries, stored, contextName) =>
                    {
                        StringComparer cmp = Resolve(stored, contextName);
                        var source = Filled(entries, cmp);
                        return twoArg.Invoke(new object[] { source, (object)cmp ?? defaultComparerArg });
                    };
                }
            }

            var factory = typeof(ValueHelper).GetMethod(nameof(MapByFactory), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(args);
            Type[] made =
            {
                typeof(System.Collections.Immutable.ImmutableDictionary<,>).MakeGenericType(args),
                typeof(System.Collections.Immutable.ImmutableSortedDictionary<,>).MakeGenericType(args),
                typeof(System.Collections.Frozen.FrozenDictionary<,>).MakeGenericType(args),
            };
            for (int kind = 0; kind < made.Length; kind++)
            {
                if (!type.IsAssignableFrom(made[kind]))
                    continue;
                int chosen = kind;
                return (entries, stored, contextName) =>
                {
                    StringComparer cmp = Resolve(stored, contextName);
                    return factory.Invoke(null, new object[] { Filled(entries, cmp), chosen, cmp });
                };
            }
            return null;
        }

        private static ConstructorInfo ComparerConstructorOf(Type type)
        {
            foreach (Type comparerType in StringComparerParameterTypes)
            {
                var ctor = type.GetConstructor(new[] { comparerType });
                if (ctor != null)
                    return ctor;
            }
            return null;
        }

        private static ConstructorInfo EntriesAndComparerConstructorOf(Type type, Type[] entriesTypes)
        {
            foreach (Type comparerType in StringComparerParameterTypes)
            {
                var ctor = type.GetConstructors().FirstOrDefault(c =>
                {
                    var p = c.GetParameters();
                    return p.Length == 2 && entriesTypes.Contains(p[0].ParameterType) && p[1].ParameterType == comparerType;
                });
                if (ctor != null)
                    return ctor;
            }
            return null;
        }

        // The constructor taking a comparer, of SortedDictionary<string, V>, SortedList<string, V> or SortedList; null
        // for any other type.
        private static ConstructorInfo OrdinalSortedMapOf(Type type)
        {
            Type definition = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
            Type comparer =
                type == typeof(System.Collections.SortedList) ? typeof(System.Collections.IComparer) :
                (definition == typeof(SortedDictionary<,>) || definition == typeof(SortedList<,>)) && type.GetGenericArguments()[0] == typeof(string)
                    ? typeof(IComparer<string>) : null;
            return comparer == null ? null : type.GetConstructor(new[] { comparer });
        }

        private static object MapByFactory<TKey, TValue>(System.Collections.IDictionary filled, int kind, StringComparer comparer)
        {
            var source = (Dictionary<TKey, TValue>)filled;
            return kind switch
            {
                0 => comparer != null
                    ? System.Collections.Immutable.ImmutableDictionary.CreateRange((IEqualityComparer<TKey>)comparer, source)
                    : System.Collections.Immutable.ImmutableDictionary.CreateRange(source),
                // Recorded comparer when stored; otherwise string keys ordinally (ISS-216, TASK-110).
                1 => comparer != null
                    ? System.Collections.Immutable.ImmutableSortedDictionary.CreateRange((IComparer<TKey>)comparer, source)
                    : typeof(TKey) == typeof(string)
                        ? System.Collections.Immutable.ImmutableSortedDictionary.CreateRange((IComparer<TKey>)StringComparer.Ordinal, source)
                        : System.Collections.Immutable.ImmutableSortedDictionary.CreateRange(source),
                _ => comparer != null
                    ? System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(source, (IEqualityComparer<TKey>)comparer)
                    : System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(source),
            };
        }

        private static System.Collections.IDictionary FillMap(System.Collections.IDictionary map, IEnumerable<KeyValuePair<object, object>> entries)
        {
            foreach (var entry in entries)
                map[entry.Key] = entry.Value;
            return map;
        }

        // The one table of how .NET map types expose their comparer (PLAN-099 section 2). Walked up the base chain so
        // subclasses and concrete FrozenDictionary implementations match. Hashtable, non-generic SortedList and
        // ReadOnlyDictionary<K, V> expose no public comparer property and record none.
        private static readonly (Type OpenGeneric, string PropertyName)[] MapComparerTable =
        {
            (typeof(Dictionary<,>), nameof(Dictionary<string, int>.Comparer)),
            (typeof(SortedDictionary<,>), nameof(SortedDictionary<string, int>.Comparer)),
            (typeof(SortedList<,>), nameof(SortedList<string, int>.Comparer)),
            (typeof(System.Collections.Immutable.ImmutableDictionary<,>), nameof(System.Collections.Immutable.ImmutableDictionary<string, int>.KeyComparer)),
            (typeof(System.Collections.Immutable.ImmutableSortedDictionary<,>), nameof(System.Collections.Immutable.ImmutableSortedDictionary<string, int>.KeyComparer)),
            (typeof(System.Collections.Frozen.FrozenDictionary<,>), nameof(System.Collections.Frozen.FrozenDictionary<string, int>.Comparer)),
            (typeof(ConcurrentDictionary<,>), nameof(ConcurrentDictionary<string, int>.Comparer)),
#if NET9_0_OR_GREATER
            (typeof(OrderedDictionary<,>), nameof(OrderedDictionary<string, int>.Comparer)),
#endif
        };

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type,
            System.Runtime.CompilerServices.StrongBox<Func<object, StoredComparer>>> MapComparerReadersByType = new();

        /// <summary>True when <paramref name="type"/> exposes a public string comparer in <see cref="MapComparerTable"/>.</summary>
        internal static bool HasPublicMapComparer(Type type) =>
            type != null && MapComparerReaderOf(type) != null;

        /// <summary>
        /// The one reader of a map's recorded string comparer (PLAN-099, ISS-216): returns a <see cref="StoredComparer"/>
        /// for well-known string comparers, or <see cref="StoredComparerKind.None"/> for default comparers, non-string
        /// keys, user-defined comparer classes, or map types with no public comparer property.
        /// </summary>
        internal static StoredComparer MapComparer(object map)
        {
            if (map == null)
                return default;
            var reader = MapComparerReaderOf(map.GetType());
            return reader == null ? default : reader(map);
        }

        private static Func<object, StoredComparer> MapComparerReaderOf(Type type) =>
            MapComparerReadersByType.GetValue(type, static t =>
                new System.Runtime.CompilerServices.StrongBox<Func<object, StoredComparer>>(BuildMapComparerReader(t))).Value;

        private static Func<object, StoredComparer> BuildMapComparerReader(Type type)
        {
            for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
            {
                if (!cur.IsGenericType)
                    continue;
                Type def = cur.GetGenericTypeDefinition();
                foreach (var (openGeneric, propName) in MapComparerTable)
                {
                    if (def != openGeneric)
                        continue;
                    if (cur.GetGenericArguments()[0] != typeof(string))
                        return null;
                    PropertyInfo prop = cur.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (prop == null)
                        return null;

                    // Built-in types (and FrozenDictionary concrete subclasses) default to EqualityComparer<string>.Default
                    // or Comparer<string>.Default. For a user subclass whose parameterless constructor sets a different
                    // comparer (e.g. OrdinalIgnoreCase), an instance explicitly constructed with EqualityComparer<string>.Default
                    // must record Ordinal so reading back does not collapse keys under the subclass's default constructor.
                    bool defaultIsEqualityDefault = true;
                    if (cur != type && def != typeof(System.Collections.Frozen.FrozenDictionary<,>) &&
                        !type.IsAbstract && type.GetConstructor(Type.EmptyTypes) != null)
                    {
                        object sampleComparer = prop.GetValue(CreateInstance(type));
                        defaultIsEqualityDefault = Equals(sampleComparer, EqualityComparer<string>.Default);
                    }

                    bool treatEqDefaultAsNone = defaultIsEqualityDefault;
                    return m => StoredComparer.From(prop.GetValue(m), treatEqDefaultAsNone);
                }
            }
            return null;
        }

        /// <summary>
        /// A map's entries, read through the non-generic <c>IDictionary</c> where it is one, otherwise as the
        /// <c>KeyValuePair&lt;K, V&gt;</c> items its generic interface enumerates (a dictionary that is only an
        /// <c>IReadOnlyDictionary&lt;K, V&gt;</c>).
        /// </summary>
        internal static IEnumerable<KeyValuePair<object, object>> MapEntries(object map)
        {
            if (map is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                    yield return new KeyValuePair<object, object>(entry.Key, entry.Value);
                yield break;
            }
            Type[] types = map == null ? null : MapArguments(map.GetType());
            if (types == null)
                yield break;
            var reader = TypedMapEntriesByType.GetValue(map.GetType(), _ => typeof(ValueHelper)
                .GetMethod(nameof(TypedMapEntries), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                .MakeGenericMethod(types));
            var typed = (IEnumerable<KeyValuePair<object, object>>)reader.Invoke(null, new[] { map });
            foreach (var entry in typed)
                yield return entry;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Type, System.Reflection.MethodInfo> TypedMapEntriesByType = new();

        // Both IDictionary<K, V> and IReadOnlyDictionary<K, V> enumerate their pairs as IEnumerable<KeyValuePair<K, V>>.
        private static IEnumerable<KeyValuePair<object, object>> TypedMapEntries<TKey, TValue>(object map)
        {
            foreach (var pair in (IEnumerable<KeyValuePair<TKey, TValue>>)map)
                yield return new KeyValuePair<object, object>(pair.Key, pair.Value);
        }

        public static string FormatScalar(object value)
        {
            if (value == null) return null;
            return value switch
            {
                DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("O", CultureInfo.InvariantCulture),
                TimeOnly t => t.ToString("O", CultureInfo.InvariantCulture),
                TimeSpan ts => ts.ToString("c", CultureInfo.InvariantCulture),
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString()
            };
        }

        public static object ParseScalar(Type targetType, string stringValue)
        {
            if (targetType == null || stringValue == null) return null;

            Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (underlying == typeof(string))
                return stringValue;

            // A char is the one character stored, whitespace too (ISS-140): the blank-text rule below made ' ', a tab
            // or a no-break space read back '\0' (a char? null), and an index rebuilt from the rows key it 0.
            if (underlying == typeof(char) && stringValue.Length == 1)
                return stringValue[0];

            if (string.IsNullOrWhiteSpace(stringValue))
                return Nullable.GetUnderlyingType(targetType) != null ? null : DefaultOf(underlying);

            if (underlying.IsEnum)
                return Enum.Parse(underlying, stringValue, ignoreCase: true);

            if (underlying == typeof(Guid))
                return Guid.Parse(stringValue);

            if (underlying == typeof(DateTime))
                return DateTime.Parse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

            if (underlying == typeof(DateTimeOffset))
                return DateTimeOffset.Parse(stringValue, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

            if (underlying == typeof(DateOnly))
                return DateOnly.Parse(stringValue, CultureInfo.InvariantCulture);

            if (underlying == typeof(TimeOnly))
                return TimeOnly.Parse(stringValue, CultureInfo.InvariantCulture);

            if (underlying == typeof(TimeSpan))
                return TimeSpan.Parse(stringValue, CultureInfo.InvariantCulture);

            if (underlying == typeof(bool))
            {
                if (bool.TryParse(stringValue, out bool b)) return b;
                if (stringValue == "1") return true;
                if (stringValue == "0") return false;
            }

            if (underlying.IsPrimitive || underlying == typeof(decimal))
                return Convert.ChangeType(stringValue, underlying, CultureInfo.InvariantCulture);

            return null;
        }

        public static bool IsNumeric(object value)
        {
            if (value == null) return false;
            return IsNumeric(value.GetType()) || double.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out _);
        }

        /// <summary>A Guid, or a nullable one.</summary>
        internal static bool IsGuid(Type type) => (Nullable.GetUnderlyingType(type) ?? type) == typeof(Guid);

        /// <summary>
        /// A key type that can be an autonumber: a number or a Guid, nullable or not (ISS-123: the Id convention compared
        /// the declared type with Guid, so a Guid? Id wasn't one). The one test, for the convention and the autonumbering.
        /// </summary>
        internal static bool IsAutonumberType(Type type) => IsNumeric(type) || IsGuid(type);

        public static bool IsNumeric(Type type)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            return underlying == typeof(sbyte)
                || underlying == typeof(byte)
                || underlying == typeof(short)
                || underlying == typeof(ushort)
                || underlying == typeof(int)
                || underlying == typeof(uint)
                || underlying == typeof(long)
                || underlying == typeof(ulong)
                || underlying == typeof(float)
                || underlying == typeof(double)
                || underlying == typeof(decimal);
        }

        public static int CompareValues(object left, object right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left == null) return -1;
            if (right == null) return 1;

            if (left.GetType() == right.GetType() && left is IComparable comparable)
                return comparable.CompareTo(right);

            if (IsNumeric(left.GetType()) && IsNumeric(right.GetType()))
            {
                decimal dLeft = Convert.ToDecimal(left, CultureInfo.InvariantCulture);
                decimal dRight = Convert.ToDecimal(right, CultureInfo.InvariantCulture);
                return dLeft.CompareTo(dRight);
            }

            return string.Compare(FormatScalar(left), FormatScalar(right), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// For the tests (null otherwise): the code this thread draws next, in place of the counter's, while it returns
        /// one. So a test can draw a code a page already holds (ISS-211).
        /// </summary>
        [ThreadStatic]
        internal static Func<string> CodesForTests;

        /// <summary>
        /// A row code: a counter from a random seed per process, mixed into 36 bits by a bijection, so one process never
        /// draws a code twice. Another process's rows may hold it: a new row's code is drawn through
        /// <see cref="Services.IOService.NewRowCode(string)"/>, which draws again while its page holds it.
        /// </summary>
        internal static string PickCode()
        {
            if (CodesForTests?.Invoke() is string forced)
                return forced;
            ulong v = (ulong)System.Threading.Interlocked.Increment(ref _codeCounter) & 0xF_FFFF_FFFFUL;
            v ^= v >> 18;
            v = (v * 0x9E3779B97UL) & 0xF_FFFF_FFFFUL;
            v ^= v >> 18;
            return string.Create(9, v, static (span, val) =>
            {
                ReadOnlySpan<char> hex = "0123456789abcdef";
                for (int i = 0; i < 9; i++)
                {
                    span[i] = hex[(int)(val & 0xFUL)];
                    val >>= 4;
                }
            });
        }

        internal static Dictionary<string, object> GetPropertyValues(Type type, object item, IEnumerable<string> propNames)
        {
            var values = new Dictionary<string, object>();
            if (propNames == null || item == null) return values;

            foreach (var propName in propNames)
            {
                PropertyInfo prop = type.GetProperty(propName);
                if (prop != null)
                {
                    object value = prop.GetValue(item);
                    if (!IsNoValue(value, prop.PropertyType))
                        values.Add(prop.Name, value);
                }
                else
                {
                    throw new PropertyKeyNameException();
                }
            }
            return values;
        }

        internal static Dictionary<string, object> GetPropertyValues(Type type, object item, Dictionary<string, string> propNames)
        {
            var values = new Dictionary<string, object>();
            if (propNames == null || item == null) return values;

            foreach (var propName in propNames)
            {
                PropertyInfo prop = type.GetProperty(propName.Key);
                if (prop != null)
                {
                    object value = prop.GetValue(item);
                    if (!IsNoValue(value, prop.PropertyType))
                        values.Add(propName.Value, value);
                }
                else
                {
                    throw new PropertyKeyNameException();
                }
            }
            return values;
        }
    }
}
