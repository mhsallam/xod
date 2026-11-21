using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Xod.Helpers;
using Xod.Services;

namespace Xod.Engines.Xml
{
    public partial class XmlEngine
    {
        /// <summary>
        /// A <c>[Children]</c> list that lists rows of a child type: the parent's type and list, the child's parent property
        /// it pairs with (<see cref="ChildParentProperty"/>, null when the child has none), and the keys by which a child row
        /// names its parent (the parent property's <c>[ParentKey]</c>s, else the convention key,
        /// <c>{ParentType}{ParentKey}</c>, on the child).
        /// </summary>
        private sealed record ListingRelation(Type ParentType, PropertyInfoItem List, PropertyInfoItem ParentProp, IReadOnlyList<ParentKeyAttribute> Keys);

        /// <summary>
        /// The parent property and the keys of the <c>[Children]</c> list <paramref name="list"/> of
        /// <paramref name="parentType"/>: the one rule for how a child row names the parent that lists it, for the write
        /// that sets a child's parent keys (<see cref="ParseChildren"/>) and for every reader of a child row's parent.
        /// </summary>
        private (PropertyInfoItem ParentProp, IReadOnlyList<ParentKeyAttribute> Keys) ListRelation(PropertyInfoItem list, Type parentType, Type childType)
        {
            PropertyInfoItem parentProp = ChildParentProperty(list, parentType, childType);
            IReadOnlyList<ParentKeyAttribute> keys = parentProp?.ParentKeys;
            if (keys == null || keys.Count == 0)
            {
                keys = Array.Empty<ParentKeyAttribute>();
                var parentPkProp = propertyService.Properties(parentType.FullName).FirstOrDefault(s => s.IsPrimaryKey);
                if (parentPkProp != null)
                {
                    var conventionChildKey = propertyService.Properties(childType.FullName)
                        .FirstOrDefault(s => ValueHelper.IsScalarType(s.PropertyType) &&
                            s.PropertyName.Equals($"{parentType.Name}{parentPkProp.PropertyName}", StringComparison.OrdinalIgnoreCase));
                    if (conventionChildKey != null)
                        keys = new[] { new ParentKeyAttribute(conventionChildKey.PropertyName, parentPkProp.PropertyName) };
                }
            }
            return (parentProp, keys);
        }

        // Per child type, the relations last worked out and the count of loaded classes they were worked out from
        // (PropertyService.LoadedTypeCount: classes are only ever added, so an equal count is the same set).
        private readonly Dictionary<Type, (int Loaded, ListingRelation[] Relations)> listingRelations = new();

        // The parent tables whose recorded schema lists rows of each child table, read once per context. One context
        // holds a database (PLAN-064), so a table made later is made by this context, of a class it has loaded.
        private Dictionary<string, List<string>> recordedListers;

        // The child types whose recorded parent classes this context has looked up.
        private readonly HashSet<Type> recordedListersLoaded = new();

        /// <summary>
        /// The <c>[Children]</c> lists that list rows of <paramref name="childType"/>: the one answer to which parents a
        /// child row can be listed by, for its own delete (<see cref="RemoveFromParentElements"/>), an update that moves it
        /// (<see cref="UnlinkFromParentsLeft"/>) and the gates that decide whether to ask. The parents are the classes this
        /// program has loaded with such a list, and the tables whose recorded schema names one, whose classes are loaded
        /// here: a child with no parent property of its own names no parent type, so its delete found none and left its
        /// entry (ISS-095). Left out: a table whose class this program doesn't have, or refuses (nothing here reads its
        /// rows), and the class of a table written before 2.0.2, which records no schema, unless this program has loaded
        /// it; a read skips an entry whose row is gone (ISS-210).
        /// </summary>
        private IReadOnlyList<ListingRelation> ListingRelations(Type childType)
        {
            LoadRecordedListers(childType);
            int loaded = propertyService.LoadedTypeCount;
            lock (listingRelations)
            {
                if (listingRelations.TryGetValue(childType, out var known) && known.Loaded == loaded)
                    return known.Relations;
            }

            var relations = new List<ListingRelation>();
            foreach (var (parentType, list) in propertyService.ChildrenListsOf(childType))
            {
                var (parentProp, keys) = ListRelation(list, parentType, childType);
                if (parentProp != null || keys.Count > 0)
                    relations.Add(new ListingRelation(parentType, list, parentProp, keys));
            }
            var result = relations.ToArray();
            lock (listingRelations)
                listingRelations[childType] = (loaded, result);
            return result;
        }

        private void LoadRecordedListers(Type childType)
        {
            Dictionary<string, List<string>> listers = recordedListers;
            if (listers == null)
            {
                listers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string tableFile in ioService.TableFileNames())
                {
                    string owner = tableFile.Substring(0, tableFile.Length - ".xtab".Length);
                    XElement stored = ioService.OpenFileOrCreate(tableFile, openOnly: true)?.Root()?.Element(Xod.Sql.SchemaManifest.Element);
                    var schema = stored == null ? null : Xod.Sql.SchemaManifest.Read(stored, owner);
                    if (schema == null)
                        continue;
                    foreach (var relation in schema.Relations.Where(r => r.Kind == "children" && !string.IsNullOrEmpty(r.Table)))
                    {
                        if (!listers.TryGetValue(relation.Table, out var owners))
                            listers[relation.Table] = owners = new List<string>();
                        if (!owners.Contains(owner))
                            owners.Add(owner);
                    }
                }
                recordedListers = listers;
            }

            lock (recordedListersLoaded)
                if (!recordedListersLoaded.Add(childType))
                    return;
            if (!listers.TryGetValue(childType.FullName, out var parents))
                return;
            foreach (string parent in parents)
            {
                // Loaded, the parent class's lists are among the loaded classes' (ChildrenListsOf). A class XOD refuses
                // when it loads holds no row this program can read, so it lists no child here: its refusal is reported
                // where the class is used, not by every delete or update of a child (review of TASK-112: each threw it).
                try { propertyService.RegisteredType(parent); }
                catch (XodException) { }
            }
        }

        /// <summary>
        /// The parent a stored child row belongs to through <paramref name="relation"/>, as an item code (<c>page.row</c>),
        /// or null: the parent its <c>refType="parent"</c> element names, else the one its stored parent key values find (a
        /// child with no parent property, a row written with no parent found, an older version's). The one rule for a row's
        /// parent, for the delete's unlink and the update's (ISS-202, ISS-095). <paramref name="row"/> is the row element or
        /// its entity.
        /// </summary>
        private string StoredParentCode(Type childType, XElement row, ListingRelation relation)
        {
            XElement named = NamedParentElement(childType, row, relation);
            if (named != null)
                return named.Value;
            XRow byKeys = ParentRowByStoredKeys(childType, row, relation);
            return byKeys?.Row == null ? null : $"{byKeys.Page.GetFileCode()}.{byKeys.Row.Attribute("code").Value}";
        }

        // The child row's refType="parent" element for the relation, when it has one naming a row.
        private static XElement NamedParentElement(Type childType, XElement row, ListingRelation relation)
        {
            if (relation.ParentProp == null)
                return null;
            XElement entity = row?.Element(childType.Name) ?? row;
            XElement named = entity?.Element(relation.ParentProp.PropertyName);
            return named != null && named.Attribute("refType")?.Value == "parent" && !string.IsNullOrEmpty(named.Value) ? named : null;
        }

        // A stored value of a row, by its property: an element or an attribute, of the row element or its entity.
        private static string StoredText(Type type, XElement row, string property) =>
            row?.Element(type.Name)?.Element(property)?.Value
            ?? row?.Element(property)?.Value
            ?? row?.Element(type.Name)?.Attribute(property)?.Value
            ?? row?.Attribute(property)?.Value;

        // The parent a stored row's parent key values find, or null.
        private XRow ParentRowByStoredKeys(Type childType, XElement row, ListingRelation relation)
        {
            if (row == null || relation.Keys.Count == 0)
                return null;
            var parentKeyValues = new Dictionary<string, object>();
            foreach (var key in relation.Keys)
            {
                var keyProp = propertyService.Properties(childType.FullName).FirstOrDefault(s => s.PropertyName == key.LocalProperty);
                string text = keyProp == null ? null : StoredText(childType, row, keyProp.PropertyName);
                if (!string.IsNullOrEmpty(text))
                    parentKeyValues[key.RemoteProperty] = ValueHelper.ParseScalar(keyProp.PropertyType, text);
            }
            if (parentKeyValues.Count == 0)
                return null;
            object parent = SelectItemsByExample(relation.ParentType, PopulateItemProperties(relation.ParentType, parentKeyValues), "*").FirstOrDefault();
            return parent == null ? null : GetRow(relation.ParentType, parent);
        }

        /// <summary>
        /// Takes a child out of the list of the parent its old row named when its new row names another (or none): the
        /// update's unlink, for every update path, the one that writes a row of a class with no relations of its own too.
        /// A row that names the same parent in both, by the same element or the same key values, is decided without
        /// looking the parent up. It ran for a child's parent property alone, in the update of a class with relations, so a
        /// child with none, moved by its parent key, stayed in its old parent's list (ISS-095).
        /// </summary>
        private void UnlinkFromParentsLeft(Type type, XElement xOldRow, XElement xNewRow, string itemCode)
        {
            foreach (var relation in ListingRelations(type))
            {
                XElement oldNamed = NamedParentElement(type, xOldRow, relation);
                XElement newNamed = NamedParentElement(type, xNewRow, relation);
                if (oldNamed != null && newNamed != null && oldNamed.Value == newNamed.Value)
                    continue;
                if (oldNamed == null && newNamed == null &&
                    relation.Keys.All(k => StoredText(type, xOldRow, k.LocalProperty) == StoredText(type, xNewRow, k.LocalProperty)))
                    continue;

                string oldParentCode = StoredParentCode(type, xOldRow, relation);
                if (oldParentCode != null && oldParentCode != StoredParentCode(type, xNewRow, relation))
                    RemoveChildEntry(RowByItemCode(relation.ParentType, oldParentCode), relation.ParentType, type, itemCode);
            }
        }

        /// <summary>
        /// Whether a stored child row belongs to a parent other than <paramref name="parentCode"/> through the list
        /// <paramref name="list"/> of <paramref name="parentType"/>, a parent that is there: a child is listed by one
        /// parent, the one its row names (<see cref="StoredParentCode"/>, the one rule). Asked by a parent's insert of each
        /// stored child it links (ISS-194), and by a delete or an update of each child it takes (ISS-208: a database written
        /// before TASK-100 can list a child twice). A row whose parent key values are this parent's stored ones,
        /// <paramref name="parentEntity"/>, is this parent's without a lookup; any other is looked up, so a parent whose
        /// key an update changes still finds its children (review of TASK-112).
        /// </summary>
        private bool ListedByAnotherParent(Type parentType, PropertyInfoItem list, XElement parentEntity, string parentCode, Type childType, string childCode)
        {
            var (parentProp, keys) = ListRelation(list, parentType, childType);
            var relation = new ListingRelation(parentType, list, parentProp, keys);
            XElement childRow = RowByItemCode(childType, childCode)?.Row;
            if (childRow == null)
                return false;

            if (parentEntity != null && NamedParentElement(childType, childRow, relation) == null && keys.Count > 0 &&
                keys.All(k => StoredText(childType, childRow, k.LocalProperty) is string text && text.Length > 0 &&
                              text == StoredText(parentType, parentEntity, k.RemoteProperty)))
                return false;
            string named = StoredParentCode(childType, childRow, relation);
            return named != null && named != parentCode && RowByItemCode(parentType, named) != null;
        }
    }
}
