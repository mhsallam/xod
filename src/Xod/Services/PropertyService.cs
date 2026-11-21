using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Xod.Helpers;

namespace Xod.Services
{
    internal class PropertyService
    {
        private static readonly object locker = new object();
        private static readonly ConcurrentDictionary<string, List<PropertyInfoItem>> properties = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, TypeMetadata> metadataCache = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, Type> registeredTypes = new(StringComparer.Ordinal);

        private readonly string[] keywords = { "dataType", "collType", "refType", "hostProp" };

        /// <summary>The refusal of a collection where an object is held, which no read gives back
        /// (<see cref="ValueHelper.CollectionInObject"/>): an <c>object</c> property (ISS-201), an item of a list of
        /// <c>object</c> or a map's value (ISS-217).</summary>
        internal static string ObjectCollectionMessage(string property, string type, Type held) =>
            $"Property '{property}' of {type} holds a {held.Name} as an object: XOD can't read a collection back from an object. " +
            "Declare the property, or a list's item type, as the collection's type.";

        /// <summary>The refusal of a string or a value in a list of <c>object</c> (ISS-218): such a list holds rows of a
        /// class (<see cref="ValueHelper.ReadsBackFromObject"/>).</summary>
        internal static string ObjectListScalarMessage(string property, string type, Type held) =>
            $"Property '{property}' of {type} holds a {held.Name} in a list of object: such a list holds rows of a class, " +
            $"and would read a {held.Name} back as an object. Declare the list's item type as the value's type.";

        /// <summary>The refusal of a string or a value in an <c>object</c> property that no <c>[GenericTypeProperty]</c>
        /// types (ISS-219): such a property reads back a row of a class (<see cref="ValueHelper.ReadsBackFromObject"/>).</summary>
        internal static string ObjectScalarMessage(string property, string type, Type held) =>
            $"Property '{property}' of {type} holds a {held.Name} as an object: an object property reads back a row of a class, " +
            $"and can't read a {held.Name} back. Declare the property as the value's type, or name the value's type with [GenericTypeProperty].";

        /// <summary>The refusal of a value in an <c>object</c> property whose <c>[GenericTypeProperty]</c> doesn't name its type
        /// (ISS-219): the value is read back by the type named (<see cref="TypeNamedBy"/>).</summary>
        internal static string ObjectTypedMessage(string property, string type, Type held, string typeProperty) =>
            $"Property '{property}' of {type} holds a {held.Name}, but its [GenericTypeProperty] '{typeProperty}' doesn't name that type, " +
            $"which XOD reads the value back by. Set '{typeProperty}' to \"{held.FullName}\".";

        /// <summary>The refusal of a declared collection a read can't give back, when its class loads (ISS-184).</summary>
        internal static string UnreadableCollectionMessage(string property, string type, Type unreadable) =>
            $"Property '{property}' of {type} is a {unreadable.Name}, which XOD can't read back: a collection property is an array, " +
            "a map, a List<T>, or an interface a List<T> implements (IList<T>, ICollection<T>, IEnumerable<T>, IReadOnlyList<T>, " +
            "IReadOnlyCollection<T>); a map is a Dictionary<K, V>, an IDictionary<K, V> or IReadOnlyDictionary<K, V>, a " +
            "ReadOnlyDictionary<K, V>, an immutable or frozen dictionary, or a class with a public parameterless constructor that " +
            "is an IDictionary; a map's keys and values are each a number, bool, char, string, enum, Guid, date or time, which it " +
            "stores as text. Mark it [NotMapped] to leave it out.";

        /// <summary>
        /// The one reader of a property's XOD attributes, those an <c>override</c> inherits from the property it overrides
        /// included (ISS-122). <c>PropertyInfo.GetCustomAttributes(true)</c> ignores <c>inherit</c> for a property (the .NET
        /// docs for <c>MemberInfo.GetCustomAttributes(Boolean)</c>), so a key, an autonumber, a unique key or
        /// <c>[NotMapped]</c> declared on a base class's <c>virtual</c> property did nothing on a derived type.
        /// <para>
        /// For each attribute type the nearest declaration wins: an override that declares a <c>[Property]</c> or a
        /// <c>[ForeignKey]</c> of its own replaces the base property's, all of them, and declares the rest by inheriting.
        /// That is .NET's rule for an attribute that allows one, made the rule for those that allow several too
        /// (<c>Attribute.GetCustomAttributes(prop, true)</c> returns both levels' <c>[ForeignKey]</c>s, and a relation with
        /// two key maps failed on insert; the review of TASK-107). An attribute whose usage says it isn't inherited isn't.
        /// </para>
        /// </summary>
        internal static Attribute[] AttributesOf(PropertyInfo prop)
        {
            var found = new List<Attribute>();
            var seen = new HashSet<Type>();
            for (PropertyInfo level = prop; level != null; level = OverriddenProperty(level))
            {
                var declaredHere = Attribute.GetCustomAttributes(level, inherit: false);
                foreach (var att in declaredHere)
                {
                    Type t = att.GetType();
                    if (seen.Contains(t) || (level != prop && !IsInherited(t)))
                        continue;
                    found.Add(att);
                }
                foreach (var att in declaredHere)
                    seen.Add(att.GetType());
            }
            return found.ToArray();
        }

        private static bool IsInherited(Type attributeType) =>
            attributeType.GetCustomAttribute<AttributeUsageAttribute>(inherit: true)?.Inherited ?? true;

        /// <summary>The property <paramref name="prop"/> overrides, or null when it overrides none.</summary>
        private static PropertyInfo OverriddenProperty(PropertyInfo prop)
        {
            MethodInfo accessor = prop.GetMethod ?? prop.SetMethod;
            if (accessor == null || accessor.GetBaseDefinition() == accessor)
                return null;
            const BindingFlags declaredOnly = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (Type t = prop.DeclaringType?.BaseType; t != null; t = t.BaseType)
            {
                var candidate = t.GetProperty(prop.Name, declaredOnly, null, prop.PropertyType,
                    prop.GetIndexParameters().Select(p => p.ParameterType).ToArray(), null);
                if (candidate != null)
                    return candidate;
            }
            return null;
        }

        internal void LoadType(Type type)
        {
            if (type == null || type == typeof(object) || ValueHelper.IsScalarType(type))
                return;

            string fullName = type.FullName;
            if (string.IsNullOrEmpty(fullName))
                return;

            if (!properties.ContainsKey(fullName) && GetPropertyTypeCategory(type) == PropertyTypeCategory.Class)
            {
                var innerTypes = new List<Type>();

                lock (locker)
                {
                    if (!properties.ContainsKey(fullName) && GetPropertyTypeCategory(type) == PropertyTypeCategory.Class)
                    {
                        var typeProps = new List<PropertyInfoItem>();
                        var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                            .Where(s => s.GetIndexParameters().Length == 0 && s.GetMethod != null)
                            .ToList();

                        foreach (var prop in props)
                        {
                            var atts = AttributesOf(prop);
                            if (atts.OfType<NotMappedAttribute>().Any())
                                continue;
                            // A value the format can't store is refused before anything is written (ISS-142): it was
                            // written as its text and read back as its default. A read-only property is never stored.
                            if (prop.CanWrite && ValueHelper.UnstorableValueType(prop.PropertyType) is Type unstorable)
                                throw new XodException($"Property '{prop.Name}' of {type.Name} holds {unstorable.Name}, which XOD " +
                                    "can't store: a property holds a number, bool, char, string, enum, Guid, DateTime, DateTimeOffset, " +
                                    "DateOnly, TimeOnly or TimeSpan, a class, or a collection of these. Mark it [NotMapped] to leave it out.");
                            // A collection a read can't give back, refused the same way (ISS-184).
                            if (prop.CanWrite && ValueHelper.UnreadableCollection(prop.PropertyType) is Type unreadable)
                                throw new XodException(UnreadableCollectionMessage(prop.Name, type.Name, unreadable));

                            PropertyTypeCategory propTypeCategory = GetPropertyTypeCategory(prop.PropertyType);
                            var propInfoItem = new PropertyInfoItem
                            {
                                Type = type,
                                TypeCategory = propTypeCategory,
                                Property = prop,
                                PropertyName = prop.Name,
                                PropertyType = prop.PropertyType,
                                IsGenericType = prop.PropertyType == typeof(object),
                                IsReadOnly = !prop.CanWrite,
                                Getter = CompileGetter(type, prop),
                                Setter = CompileSetter(type, prop),
                                ScalarKind = ClassifyScalarKind(prop.PropertyType),
                                Utf8NameBytes = System.Text.Encoding.UTF8.GetBytes(prop.Name),
                                Utf8OpenTag = System.Text.Encoding.UTF8.GetBytes($"<{prop.Name}>"),
                                Utf8CloseTag = System.Text.Encoding.UTF8.GetBytes($"</{prop.Name}>")
                            };
                            PopulateTypedAccessors(type, prop, propInfoItem);

                            propInfoItem.IsPrimaryKey = atts.OfType<PrimaryKeyAttribute>().Any();

                            var foreignKeyAtts = atts.OfType<ForeignKeyAttribute>().ToList();
                            if (foreignKeyAtts.Count > 0)
                                propInfoItem.ForeignKeys = foreignKeyAtts;

                            var parentKeyAtts = atts.OfType<ParentKeyAttribute>().ToList();
                            if (parentKeyAtts.Count > 0)
                                propInfoItem.ParentKeys = parentKeyAtts;

                            var propertyAtt = atts.OfType<PropertyAttribute>().FirstOrDefault();
                            if (propertyAtt != null)
                            {
                                propInfoItem.Cascade = propertyAtt.Cascade;
                                propInfoItem.IsAutonumber = propertyAtt.AutoNumber;
                                propInfoItem.IsIndexed = propertyAtt.Indexed;
                                propInfoItem.ValuePosition = propertyAtt.Position;
                                propInfoItem.SeedSetting = propertyAtt.IdentitySeedGiven;
                                propInfoItem.IncrementSetting = propertyAtt.IdentityIncrementGiven;
                            }

                            propInfoItem.IsRequired = atts.OfType<RequiredAttribute>().Any();
                            propInfoItem.IsUnique = atts.OfType<UniqueKeyAttribute>().Any();
                            if (propInfoItem.IsPrimaryKey || propInfoItem.IsUnique)
                                propInfoItem.IsIndexed = true;

                            propInfoItem.IsMarkup = atts.OfType<MarkupAttribute>().Any();

                            var cryptoAtt = atts.OfType<CryptoAttribute>().FirstOrDefault();
                            propInfoItem.Encryption = cryptoAtt?.Method ?? CryptoMethod.None;

                            if (propTypeCategory == PropertyTypeCategory.Array)
                                propInfoItem.CollectionItemType = prop.PropertyType.GetElementType();
                            else if (propTypeCategory == PropertyTypeCategory.GenericCollection)
                                propInfoItem.CollectionItemType = prop.PropertyType.GetGenericArguments().FirstOrDefault();

                            var childrenAtt = atts.OfType<ChildrenAttribute>().FirstOrDefault();
                            if (childrenAtt != null)
                            {
                                propInfoItem.ReferenceType = PropertyReferenceType.Children;
                                if (propertyAtt == null || propertyAtt.Cascade == CascadeOptions.None)
                                    propInfoItem.Cascade = CascadeOptions.Delete;
                                propInfoItem.ChildParentProperty = childrenAtt.RemoteParentProperty;
                            }
                            else if ((propTypeCategory == PropertyTypeCategory.Array || propTypeCategory == PropertyTypeCategory.GenericCollection) &&
                                     propInfoItem.CollectionItemType != null &&
                                     !ValueHelper.IsScalarType(propInfoItem.CollectionItemType))
                            {
                                var childTypeProps = propInfoItem.CollectionItemType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                                bool childPointsToParent = childTypeProps.Any(p =>
                                    p.PropertyType == type ||
                                    (ValueHelper.IsScalarType(p.PropertyType) && p.Name.Equals($"{type.Name}Id", StringComparison.OrdinalIgnoreCase)));

                                if (childPointsToParent)
                                {
                                    propInfoItem.ReferenceType = PropertyReferenceType.Children;
                                    if (propertyAtt == null || propertyAtt.Cascade == CascadeOptions.None)
                                        propInfoItem.Cascade = CascadeOptions.Delete;
                                }
                            }

                            var genericTypeAtt = atts.OfType<GenericTypePropertyAttribute>().FirstOrDefault();
                            if (prop.PropertyType == typeof(object) && genericTypeAtt != null)
                                propInfoItem.GenericTypeProperty = genericTypeAtt.Name;

                            // Setting reference type
                            if (propInfoItem.ReferenceType != PropertyReferenceType.Children)
                            {
                                if (propTypeCategory == PropertyTypeCategory.None ||
                                    propTypeCategory == PropertyTypeCategory.ValueTypeArray ||
                                    propTypeCategory == PropertyTypeCategory.ValueTypeCollection ||
                                    propTypeCategory == PropertyTypeCategory.Dictionary)
                                {
                                    propInfoItem.ReferenceType = PropertyReferenceType.None;
                                }
                                else if (foreignKeyAtts.Count > 0)
                                {
                                    if (prop.PropertyType.GetProperties()
                                        .Any(s => s.PropertyType == type && AttributesOf(s).OfType<ForeignKeyAttribute>().Any()))
                                        propInfoItem.ReferenceType = PropertyReferenceType.SelfForeign;
                                    else
                                        propInfoItem.ReferenceType = PropertyReferenceType.Foreign;
                                }
                                else if (parentKeyAtts.Count > 0)
                                {
                                    propInfoItem.ReferenceType = PropertyReferenceType.Parent;
                                }
                                else if (propTypeCategory == PropertyTypeCategory.Class)
                                {
                                    var targetTypeProps = prop.PropertyType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
                                    var targetPkProp = targetTypeProps.FirstOrDefault(p => AttributesOf(p).OfType<PrimaryKeyAttribute>().Any())
                                        ?? targetTypeProps.FirstOrDefault(p => p.Name == "Id");

                                    if (targetPkProp != null)
                                    {
                                        bool targetHasCollectionOfThis = targetTypeProps.Any(tp =>
                                        {
                                            if (tp.PropertyType.IsArray && tp.PropertyType.GetElementType() == type)
                                                return true;
                                            if (tp.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(tp.PropertyType) && tp.PropertyType.IsGenericType)
                                                return tp.PropertyType.GetGenericArguments().FirstOrDefault() == type;
                                            return false;
                                        });

                                        var localKeyProp = props.FirstOrDefault(p =>
                                            ValueHelper.IsScalarType(p.PropertyType) &&
                                            (p.Name.Equals($"{prop.Name}{targetPkProp.Name}", StringComparison.OrdinalIgnoreCase) ||
                                             p.Name.Equals($"{prop.PropertyType.Name}{targetPkProp.Name}", StringComparison.OrdinalIgnoreCase)));

                                        if (targetHasCollectionOfThis)
                                        {
                                            propInfoItem.ReferenceType = PropertyReferenceType.Parent;
                                            propInfoItem.ParentKeys = new List<ParentKeyAttribute>
                                            {
                                                new ParentKeyAttribute(localKeyProp?.Name, targetPkProp.Name)
                                            };
                                        }
                                        else if (localKeyProp != null)
                                        {
                                            propInfoItem.ReferenceType = PropertyReferenceType.Foreign;
                                            propInfoItem.ForeignKeys = new List<ForeignKeyAttribute>
                                            {
                                                new ForeignKeyAttribute(localKeyProp.Name, targetPkProp.Name)
                                            };
                                        }
                                        else
                                        {
                                            propInfoItem.ReferenceType = PropertyReferenceType.Reference;
                                        }
                                    }
                                    else
                                    {
                                        // No implicit cascade (ISS-187): a row owns the keyless row such a property
                                        // names by its type (XmlEngine.OwnedRows), and an object property may hold a
                                        // keyed row other rows link, which an implicit Delete took with it.
                                        propInfoItem.ReferenceType = PropertyReferenceType.Complex;
                                    }
                                }
                                else
                                {
                                    propInfoItem.ReferenceType = PropertyReferenceType.Reference;
                                }
                            }

                            typeProps.Add(propInfoItem);

                            if (prop.PropertyType != type && prop.PropertyType != typeof(object))
                            {
                                if (propTypeCategory == PropertyTypeCategory.Array)
                                    innerTypes.Add(prop.PropertyType.GetElementType());
                                else if (propTypeCategory == PropertyTypeCategory.GenericCollection)
                                    innerTypes.Add(prop.PropertyType.GetGenericArguments().FirstOrDefault());
                                else if (propTypeCategory == PropertyTypeCategory.Class)
                                    innerTypes.Add(prop.PropertyType);
                            }
                        }

                        // Convention: If no [PrimaryKey] attribute is specified, use property named "Id" as PrimaryKey + AutoNumber
                        if (!typeProps.Any(s => s.IsPrimaryKey))
                        {
                            var primaryKeyProperty = typeProps.FirstOrDefault(s => s.PropertyName == "Id");
                            if (primaryKeyProperty != null)
                            {
                                primaryKeyProperty.IsPrimaryKey = true;
                                primaryKeyProperty.IsIndexed = true;
                                if (ValueHelper.IsAutonumberType(primaryKeyProperty.PropertyType))
                                {
                                    primaryKeyProperty.IsAutonumber = true;
                                }
                            }
                        }

                        // Autonumber seeds and increments, once every autonumber is known (the Id convention
                        // above included).
                        foreach (var p in typeProps.Where(p => p.IsAutonumber))
                            ReadIdentitySettings(type, p);

                        // [Crypto] rules, checked once every key is known (the Id convention above included).
                        foreach (var p in typeProps.Where(p => p.Encryption != CryptoMethod.None))
                        {
                            // It protects a string; elsewhere 2.0 ignored it and stored the plain value (ISS-064).
                            if (p.PropertyType != typeof(string))
                                throw new CryptoDataTypeException(
                                    $"Property '{p.PropertyName}' of {type.Name} is [Crypto], which protects a string property only.");
                            // An index keys the plaintext a [Crypto] property is meant to hide, and a rebuilt one
                            // keys the stored form instead (ISS-063): no index, key or unique constraint.
                            if (p.IsIndexed || p.IsPrimaryKey || p.IsUnique)
                                throw new IndexDataTypeException(
                                    $"Property '{p.PropertyName}' of {type.Name} is [Crypto], so it can't be indexed, unique or a key: its index would hold the plaintext.");
                        }

                        // Mark scalar properties that serve as local ForeignKey or ParentKey columns
                        var relKeyNames = typeProps
                            .SelectMany(p => (p.ForeignKeys?.Select(fk => fk.LocalProperty) ?? Enumerable.Empty<string>())
                                .Concat(p.ParentKeys?.Select(pk => pk.LocalProperty) ?? Enumerable.Empty<string>()))
                            .Where(n => !string.IsNullOrEmpty(n))
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);

                        foreach (var tp in typeProps)
                        {
                            if (relKeyNames.Contains(tp.PropertyName))
                                tp.IsRelationshipKey = true;
                        }

                        var activeProps = typeProps.Where(s => !s.IsReadOnly && !s.IsNotMapped).ToList();
                        properties[fullName] = activeProps;
                        metadataCache[fullName] = BuildTypeMetadata(type, activeProps);
                    }
                }

                CheckReservedKeywords(type);

                foreach (var innerType in innerTypes)
                {
                    if (innerType != null && innerType != typeof(object))
                        LoadType(innerType);
                }
            }

            // Registered once it has loaded (review of ISS-142): a class refused part way through its load used to stay
            // registered, so the next lookup by name found it with no properties.
            registeredTypes[fullName] = type;
        }

        /// <summary>
        /// The one reading of an autonumber's [Property(IdentitySeed, IdentityIncrement)] (ISS-047): each a whole
        /// number, the seed 1 or more (0 means a value the item leaves unset) and within the whole numbers the
        /// property's type holds exactly, the increment 1 or more; otherwise the type is refused when it loads. A
        /// Guid autonumber is a new Guid each time, so it takes neither. Before, [Property(IdentitySeed = ...)]
        /// didn't compile (the properties were dynamic, which C# refuses in an attribute); a subclass of the
        /// attribute could set them, and they were read as int.
        /// </summary>
        private static void ReadIdentitySettings(Type type, PropertyInfoItem p)
        {
            Type t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            if (ValueHelper.IsGuid(t))
            {
                if (p.SeedSetting != null || p.IncrementSetting != null)
                    throw new AutonumberSeedException(type.Name, p.PropertyName, "a Guid autonumber is a new Guid each time: it takes no IdentitySeed or IdentityIncrement.");
                return;
            }
            if (!ValueHelper.IsNumeric(t))
                return;

            decimal Whole(object setting, string name)
            {
                if (setting == null)
                    return PropertyAttribute.DefaultIdentity;
                decimal value;
                try
                {
                    if (!ValueHelper.IsNumeric(setting.GetType()))
                        throw new FormatException();
                    value = Convert.ToDecimal(setting, System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (Exception e) when (e is FormatException || e is InvalidCastException || e is OverflowException)
                {
                    throw new AutonumberSeedException(type.Name, p.PropertyName, $"{name} must be a whole number; it is {setting} ({setting.GetType().Name}).");
                }
                if (value != decimal.Truncate(value))
                    throw new AutonumberSeedException(type.Name, p.PropertyName, $"{name} must be a whole number; it is {setting}.");
                return value;
            }

            decimal seed = Whole(p.SeedSetting, nameof(PropertyAttribute.IdentitySeed));
            decimal increment = Whole(p.IncrementSetting, nameof(PropertyAttribute.IdentityIncrement));
            if (increment < 1)
                throw new AutonumberSeedException(type.Name, p.PropertyName, $"{nameof(PropertyAttribute.IdentityIncrement)} must be 1 or more; it is {increment}.");

            if (seed < 1)
                throw new AutonumberSeedException(type.Name, p.PropertyName, $"{nameof(PropertyAttribute.IdentitySeed)} must be 1 or more (0 means a value the item leaves unset); it is {seed}.");
            AutonumberService.WholeRange(t, out _, out decimal max);
            if (seed > max)
                throw new AutonumberSeedException(type.Name, p.PropertyName, $"{nameof(PropertyAttribute.IdentitySeed)} {seed} is beyond the whole numbers a {t.Name} holds exactly ({max}).");
            if (increment > max)
                throw new AutonumberSeedException(type.Name, p.PropertyName, $"{nameof(PropertyAttribute.IdentityIncrement)} {increment} is outside the range of {t.Name}.");

            p.Seed = seed;
            p.Increment = increment;
        }

        private static ScalarPropertyKind ClassifyScalarKind(Type propType)
        {
            if (propType == null) return ScalarPropertyKind.None;
            if (propType == typeof(string)) return ScalarPropertyKind.String;
            if (propType == typeof(int)) return ScalarPropertyKind.Int32;
            if (propType == typeof(long)) return ScalarPropertyKind.Int64;
            if (propType == typeof(double)) return ScalarPropertyKind.Double;
            if (propType == typeof(decimal)) return ScalarPropertyKind.Decimal;
            if (propType == typeof(bool)) return ScalarPropertyKind.Boolean;
            if (propType == typeof(Guid)) return ScalarPropertyKind.Guid;
            if (propType == typeof(DateTime)) return ScalarPropertyKind.DateTime;
            return ValueHelper.IsScalarType(propType) ? ScalarPropertyKind.OtherScalar : ScalarPropertyKind.None;
        }

        private static void PopulateTypedAccessors(Type declaringType, PropertyInfo prop, PropertyInfoItem item)
        {
            if (prop == null || declaringType.IsValueType || declaringType.ContainsGenericParameters)
                return;

            switch (item.ScalarKind)
            {
                case ScalarPropertyKind.String:
                    item.StringGetter = CompileTypedGetter<string>(declaringType, prop);
                    item.StringSetter = CompileTypedSetter<string>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Int32:
                    item.IntGetter = CompileTypedGetter<int>(declaringType, prop);
                    item.IntSetter = CompileTypedSetter<int>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Int64:
                    item.LongGetter = CompileTypedGetter<long>(declaringType, prop);
                    item.LongSetter = CompileTypedSetter<long>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Double:
                    item.DoubleGetter = CompileTypedGetter<double>(declaringType, prop);
                    item.DoubleSetter = CompileTypedSetter<double>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Decimal:
                    item.DecimalGetter = CompileTypedGetter<decimal>(declaringType, prop);
                    item.DecimalSetter = CompileTypedSetter<decimal>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Boolean:
                    item.BoolGetter = CompileTypedGetter<bool>(declaringType, prop);
                    item.BoolSetter = CompileTypedSetter<bool>(declaringType, prop);
                    break;
                case ScalarPropertyKind.Guid:
                    item.GuidGetter = CompileTypedGetter<Guid>(declaringType, prop);
                    item.GuidSetter = CompileTypedSetter<Guid>(declaringType, prop);
                    break;
            }
        }

        private static Func<object, TProp> CompileTypedGetter<TProp>(Type declaringType, PropertyInfo prop)
        {
            if (!prop.CanRead) return null;
            try
            {
                var instanceParam = Expression.Parameter(typeof(object), "instance");
                var typedInstance = Expression.Convert(instanceParam, declaringType);
                var propAccess = Expression.Property(typedInstance, prop);
                return Expression.Lambda<Func<object, TProp>>(propAccess, instanceParam).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Action<object, TProp> CompileTypedSetter<TProp>(Type declaringType, PropertyInfo prop)
        {
            if (!prop.CanWrite || prop.SetMethod == null) return null;
            try
            {
                var instanceParam = Expression.Parameter(typeof(object), "instance");
                var valueParam = Expression.Parameter(typeof(TProp), "value");
                var typedInstance = Expression.Convert(instanceParam, declaringType);
                var assign = Expression.Assign(Expression.Property(typedInstance, prop), valueParam);
                return Expression.Lambda<Action<object, TProp>>(assign, instanceParam, valueParam).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<object, object> CompileGetter(Type declaringType, PropertyInfo prop)
        {
            if (prop == null || !prop.CanRead || declaringType.IsValueType || declaringType.ContainsGenericParameters)
                return null;

            try
            {
                var instanceParam = Expression.Parameter(typeof(object), "instance");
                var typedInstance = Expression.Convert(instanceParam, declaringType);
                var propAccess = Expression.Property(typedInstance, prop);
                var boxedResult = Expression.Convert(propAccess, typeof(object));
                return Expression.Lambda<Func<object, object>>(boxedResult, instanceParam).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Action<object, object> CompileSetter(Type declaringType, PropertyInfo prop)
        {
            if (prop == null || !prop.CanWrite || prop.SetMethod == null || declaringType.IsValueType || declaringType.ContainsGenericParameters)
                return null;

            try
            {
                var instanceParam = Expression.Parameter(typeof(object), "instance");
                var valueParam = Expression.Parameter(typeof(object), "value");
                var typedInstance = Expression.Convert(instanceParam, declaringType);
                var typedValue = Expression.Convert(valueParam, prop.PropertyType);
                var assign = Expression.Assign(Expression.Property(typedInstance, prop), typedValue);
                return Expression.Lambda<Action<object, object>>(assign, instanceParam, valueParam).Compile();
            }
            catch
            {
                return null;
            }
        }

        internal TypeMetadata GetMetadata(Type type)
        {
            if (type == null)
                return null;

            string key = type.FullName;
            if (!string.IsNullOrEmpty(key) && metadataCache.TryGetValue(key, out var meta))
                return meta;

            LoadType(type);
            return !string.IsNullOrEmpty(key) && metadataCache.TryGetValue(key, out meta) ? meta : null;
        }

        private static TypeMetadata BuildTypeMetadata(Type type, List<PropertyInfoItem> activeProps)
        {
            var allArr = activeProps.ToArray();
            var writeArr = activeProps
                .Where(s => !s.IsNotMapped)
                .OrderByDescending(s => s.PropertyType != null && ValueHelper.IsScalarType(s.PropertyType))
                .ToArray();
            var readArr = activeProps
                .Where(s => !s.IsNotMapped && !s.IsReadOnly)
                .OrderBy(s => s.TypeCategory)
                .ToArray();

            var readMap = new Dictionary<string, PropertyInfoItem>(readArr.Length, StringComparer.Ordinal);
            foreach (var p in readArr)
            {
                readMap[p.PropertyName] = p;
            }

            var pkArr = activeProps
                .Where(s => s.IsPrimaryKey)
                .OrderBy(s => s.PropertyName)
                .ToArray();
            var uniqueArr = activeProps.Where(s => s.IsUnique).ToArray();
            var indexedArr = activeProps.Where(s => s.IsIndexed || s.IsPrimaryKey || s.IsUnique).ToArray();
            var reqArr = activeProps.Where(s => s.IsRequired && !s.IsAutonumber).ToArray();
            var autoArr = activeProps.Where(s => s.IsAutonumber).ToArray();

            bool isStandalone = activeProps.All(p =>
                p.IsNotMapped ||
                p.TypeCategory == PropertyTypeCategory.None ||
                p.TypeCategory == PropertyTypeCategory.ValueTypeArray ||
                p.TypeCategory == PropertyTypeCategory.ValueTypeCollection ||
                p.TypeCategory == PropertyTypeCategory.Dictionary);

            bool hasAttrs = readArr.Any(p => p.ValuePosition == ValuePosition.Attribute);
            bool hasDefaults = readArr.Any(p => p.DefaultValue != null && !p.DefaultValue.Equals(ValueHelper.DefaultOf(p.PropertyType)));

            bool validPkTypes = true;
            foreach (var primaryProp in pkArr)
            {
                Type pt = Nullable.GetUnderlyingType(primaryProp.PropertyType) ?? primaryProp.PropertyType;
                if ((pt.IsClass && pt != typeof(string)) || pt.IsArray || pt == typeof(DateTime))
                {
                    validPkTypes = false;
                    break;
                }
            }

            bool isPureScalarStandalone =
                isStandalone &&
                !hasAttrs &&
                !hasDefaults &&
                writeArr.All(p =>
                    p.TypeCategory == PropertyTypeCategory.None &&
                    p.ScalarKind != ScalarPropertyKind.None &&
                    p.ValuePosition != ValuePosition.Attribute &&
                    p.Encryption == CryptoMethod.None &&
                    !p.IsMarkup &&
                    !p.IsGenericType);

            return new TypeMetadata
            {
                Type = type,
                InstanceFactory = ValueHelper.GetFactory(type),
                AllProperties = allArr,
                WriteProperties = writeArr,
                ReadProperties = readArr,
                ReadPropertyMap = readMap,
                PrimaryKeyProperties = pkArr,
                UniqueProperties = uniqueArr,
                IndexedProperties = indexedArr,
                RequiredNonAutoProperties = reqArr,
                AutonumberProperties = autoArr,
                IsStandalone = isStandalone,
                IsPureScalarStandalone = isPureScalarStandalone,
                HasAttributeProperties = hasAttrs,
                HasDefaultValueProperties = hasDefaults,
                HasValidPrimaryKeyTypes = validPkTypes,
                Utf8EntityOpenTag = System.Text.Encoding.UTF8.GetBytes($"<{type.Name}>"),
                Utf8EntityCloseTag = System.Text.Encoding.UTF8.GetBytes($"</{type.Name}>")
            };
        }

        internal bool HasPrimaryKey(Type type)
        {
            if (type == null) return false;
            var meta = GetMetadata(type);
            return meta != null && meta.PrimaryKeyProperties.Length > 0;
        }

        internal IReadOnlyList<PropertyInfoItem> Properties(string key)
        {
            if (string.IsNullOrEmpty(key))
                return Array.Empty<PropertyInfoItem>();

            if (properties.TryGetValue(key, out var list) && list != null)
                return list;

            return Array.Empty<PropertyInfoItem>();
        }

        /// <summary>The count of classes loaded in this process. A class is only ever added (LoadType, once per class),
        /// so an equal count is the same set: a cache of what the loaded classes declare is kept by it.</summary>
        internal int LoadedTypeCount => properties.Count;

        private static int childrenListsLoaded = -1;
        private static Dictionary<Type, (Type Parent, PropertyInfoItem List)[]> childrenListsByItem = new();

        /// <summary>
        /// The <c>[Children]</c> lists of the classes loaded in this process whose items are <paramref name="childType"/>,
        /// with the class that declares each: the lists that can list a row of it.
        /// </summary>
        internal IReadOnlyList<(Type Parent, PropertyInfoItem List)> ChildrenListsOf(Type childType)
        {
            lock (locker)
            {
                if (childrenListsLoaded != properties.Count)
                {
                    childrenListsByItem = properties.Values
                        .SelectMany(list => list)
                        .Where(p => p.ReferenceType == PropertyReferenceType.Children && p.CollectionItemType != null && p.Type != null)
                        .GroupBy(p => p.CollectionItemType)
                        .ToDictionary(g => g.Key, g => g.Select(p => (p.Type, p)).ToArray());
                    childrenListsLoaded = properties.Count;
                }
                return childrenListsByItem.TryGetValue(childType, out var lists) ? lists : Array.Empty<(Type, PropertyInfoItem)>();
            }
        }

        /// <summary>
        /// The type an <c>object</c> property's <c>[GenericTypeProperty]</c> names for <paramref name="item"/>: the registered
        /// type whose full name the named property holds, or null (no such property, a null name, a name no type has). The
        /// one answer, for the reader, which reads the value back by it, and the writer, which refuses a value of another
        /// type (ISS-219: one was written, and every read of its row threw or read it back wrong).
        /// </summary>
        internal Type TypeNamedBy(PropertyInfoItem prop, object item)
        {
            if (string.IsNullOrEmpty(prop.GenericTypeProperty) || item == null)
                return null;
            var named = Properties(item.GetActualType().FullName).FirstOrDefault(s => s.PropertyName == prop.GenericTypeProperty);
            object name = named?.GetValue(item);
            return name == null ? null : RegisteredType(name.ToString());
        }

        internal Type RegisteredType(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (registeredTypes.TryGetValue(key, out var t)) return t;

            if (properties.TryGetValue(key, out var list) && list != null)
                return list.FirstOrDefault()?.Type;

            // Search loaded assemblies as fallback
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var found = asm.GetType(key, throwOnError: false);
                if (found != null)
                {
                    LoadType(found);
                    return found;
                }
            }

            return null;
        }

        internal Type RegisteredTypeByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;

            foreach (var kvp in registeredTypes)
            {
                if (kvp.Value.Name.Equals(name, StringComparison.Ordinal) ||
                    kvp.Key.EndsWith("." + name, StringComparison.Ordinal))
                {
                    return kvp.Value;
                }
            }

            foreach (var kvp in properties)
            {
                string[] parts = kvp.Key.Split('.');
                if (parts.Length > 0 && parts.Last().Equals(name, StringComparison.Ordinal))
                {
                    var fp = kvp.Value.FirstOrDefault();
                    if (fp != null) return fp.Type;
                }
            }

            return null;
        }

        internal PropertyTypeCategory GetPropertyTypeCategory(Type type)
        {
            if (type == null || ValueHelper.IsScalarType(type))
                return PropertyTypeCategory.None;

            if (type.IsArray && type.GetArrayRank() == 1)
            {
                Type childType = type.GetElementType();
                return ValueHelper.IsScalarType(childType)
                    ? PropertyTypeCategory.ValueTypeArray
                    : PropertyTypeCategory.Array;
            }

            if (ValueHelper.IsMapType(type))
                return PropertyTypeCategory.Dictionary;

            if (type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type) && type.IsGenericType)
            {
                Type childType = type.GetGenericArguments().FirstOrDefault();
                if (childType != null)
                {
                    return ValueHelper.IsScalarType(childType)
                        ? PropertyTypeCategory.ValueTypeCollection
                        : PropertyTypeCategory.GenericCollection;
                }
            }

            if (type.IsClass)
                return PropertyTypeCategory.Class;

            return PropertyTypeCategory.None;
        }

        internal void CheckReservedKeywords(Type type)
        {
            var primaryProps = Properties(type.FullName)
                .Where(s => s.IsPrimaryKey && IsReservedKeyword(s.PropertyName));
            if (primaryProps.Any())
                throw new ReservedKeyWordException();
        }

        internal bool IsReservedKeyword(string keyword) => keywords.Contains(keyword);
    }
}
