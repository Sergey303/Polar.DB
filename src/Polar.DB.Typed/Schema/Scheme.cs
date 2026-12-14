using System.Reflection;
using System.Text.Json;
using Polar.Universal;

namespace Polar.DB.Typed.Schema;

internal sealed class Scheme<T>
{
    private readonly ConstructorInfo _constructor;
    private readonly FieldScheme _keyField;
    private readonly HashSet<string> _externalKeyNames;

    public Scheme(
        string storageName,
        PType recordType,
        IReadOnlyList<FieldScheme> fields,
        FieldScheme keyField,
        IReadOnlyCollection<string> externalKeyNames,
        ConstructorInfo constructor, bool tombstonesEnabled = false)
    {
        StorageName = storageName;
        RecordType = recordType;
        TombstonesEnabled = tombstonesEnabled;
        Fields = fields;
        _keyField = keyField;
        _externalKeyNames = new HashSet<string>(externalKeyNames, StringComparer.Ordinal);
        _constructor = constructor;
        if (TombstonesEnabled) RebuildPhysicalRecordType();
    }

    internal const string TombstoneField = "$polar_deleted_v1";
    public bool TombstonesEnabled { get; }

    private void RebuildPhysicalRecordType()
    {
        var fields = Fields.Select(f => new NamedType(f.Name, f.PolarType));
        if (TombstonesEnabled)
            fields = fields.Append(new NamedType(TombstoneField, new PType(PTypeEnumeration.boolean)));
        RecordType = new PTypeRecord(fields.ToArray());
    }

    public bool IsDeleted(object record) =>
        TombstonesEnabled && (bool)((object[])record)[Fields.Count];

    public object CreateTombstone(object previous)
    {
        if (!TombstonesEnabled) throw new NotSupportedException("Deletion requires EnableDeletion on a new table.");
        var record = (object[])((object[])previous).Clone();
        record[Fields.Count] = true;
        return record;
    }

    public string StorageName { get; }
    public PType RecordType { get; private set; }
    public IReadOnlyList<FieldScheme> Fields { get; }
    public string KeyName => _keyField.Name;
    public string KeyClrTypeName => _keyField.ClrType.FullName ?? _keyField.ClrType.Name;

    public IReadOnlyList<string> FieldNames => Fields
        .Select(item => item.Name)
        .ToArray();

    public IReadOnlyList<string> ExternalKeyNames => Fields
        .Where(item => _externalKeyNames.Contains(item.Name))
        .Select(item => item.Name)
        .ToArray();

    public object ToRecord(T value)
    {
        object[] record = new object[Fields.Count + (TombstonesEnabled ? 1 : 0)];
        foreach (FieldScheme field in Fields)
            record[field.Index] = field.ToStorageValue(field.Property.GetValue(value))!;
        if (TombstonesEnabled) record[Fields.Count] = false;
        return record;
    }

    public T FromRecord(object record)
    {
        if (IsDeleted(record)) throw new InvalidOperationException("Cannot hydrate a deleted record.");
        object[] fields = (object[])record;
        object?[] args = new object?[Fields.Count];
        foreach (FieldScheme field in Fields)
            args[field.Index] = field.FromStorageValue(fields[field.Index]);
        return (T)_constructor.Invoke(args);
    }

    public IComparable GetRecordKey(object record)
    {
        object key = ((object[])record)[_keyField.Index];
        return (IComparable)key;
    }

    public IComparable NormalizeKey(IComparable key) => _keyField.ToComparableStorageKey(key);

    public int HashKey(IComparable key) => StableHash.OfKey(key);

    public void ConfigurePrimaryKey(USequence sequence)
    {
        if (sequence == null) throw new ArgumentNullException(nameof(sequence));

        var keyIndex = _keyField.Index;
        switch (_keyField.PolarType.Vid)
        {
            case PTypeEnumeration.integer:
                sequence.SetPrimaryKey<int>(
                    record => (int)((object[])record)[keyIndex],
                    StableHash.OfInt32);
                return;

            case PTypeEnumeration.sstring:
                sequence.SetPrimaryKey<string>(
                    record => (string)((object[])record)[keyIndex],
                    StableHash.OfString);
                return;

            case PTypeEnumeration.guid:
                sequence.SetPrimaryKey<Guid>(
                    record => (Guid)((object[])record)[keyIndex],
                    StableHash.OfGuid);
                return;

            default:
                throw new InvalidOperationException(
                    $"Primary key field '{_keyField.Name}' uses unsupported storage type '{_keyField.PolarType.Vid}'.");
        }
    }

    public FieldScheme GetField(string name)
    {
        foreach (FieldScheme field in Fields)
        {
            if (string.Equals(field.Name, name, StringComparison.Ordinal))
                return field;
        }

        throw new InvalidOperationException($"Field '{name}' is not part of {typeof(T).Name}.");
    }

    public FieldScheme GetExternalKey(string name)
    {
        FieldScheme field = GetField(name);
        if (_externalKeyNames.Contains(name))
            return field;

        throw new InvalidOperationException(
            $"Field '{name}' is not configured as an external key for {typeof(T).Name}. " +
            $"Add options.ExternalKey(x => x.{name}) in the DbSet constructor.");
    }

    public SchemeSnapshot Snapshot() => new(
        typeof(T).FullName ?? typeof(T).Name,
        StorageName,
        _keyField.Name,
        Fields.Select(item => new SchemeFieldSnapshot(
            item.Name,
            item.ClrType.FullName ?? item.ClrType.Name,
            item.PolarType.Vid.ToString(),
            item.Index,
            item.Index == _keyField.Index)).Concat(TombstonesEnabled
            ? new[] { new SchemeFieldSnapshot(TombstoneField, typeof(bool).FullName!,
                PTypeEnumeration.boolean.ToString(), Fields.Count, false) }
            : Array.Empty<SchemeFieldSnapshot>()).ToArray());

    public void SaveOrValidate(string tablePath)
    {
        Directory.CreateDirectory(tablePath);
        string schemaPath = Path.Combine(tablePath, "schema.json");
        SchemeSnapshot current = Snapshot();
        string currentJson = ToJson(current);

        if (!File.Exists(schemaPath))
        {
            if (TombstonesEnabled && File.Exists(Path.Combine(tablePath, "data-00.bin")) &&
                new FileInfo(Path.Combine(tablePath, "data-00.bin")).Length > 0)
                throw new SchemeCompatibilityException(tablePath, schemaPath,
                    "Cannot infer a deletion-enabled layout for existing data without its schema.");

            NativeGuidDataFileValidator.Validate(RecordType, Fields, tablePath, schemaPath);
            GuidStorageIdentity.Ensure(tablePath, schemaPath, current, RecordType, Fields);
            SchemaJsonFile.WriteAtomic(schemaPath, currentJson);
            return;
        }

        string existingJson = SchemaJsonFile.Read(schemaPath);
        if (string.Equals(existingJson.Trim(), currentJson.Trim(), StringComparison.Ordinal))
        {
            NativeGuidDataFileValidator.Validate(RecordType, Fields, tablePath, schemaPath);
            GuidStorageIdentity.Ensure(tablePath, schemaPath, current, RecordType, Fields);
            return;
        }

        SchemeSnapshot stored = ReadStoredSnapshot(existingJson, tablePath, schemaPath);
        ApplyStoredStorageCompatibility(stored);
        current = Snapshot();

        if (SchemeSnapshotComparer.AreCompatible(stored, current))
        {
            NativeGuidDataFileValidator.Validate(RecordType, Fields, tablePath, schemaPath);
            GuidStorageIdentity.Ensure(tablePath, schemaPath, current, RecordType, Fields);
            if (stored.Fields.Any(field => SchemeSnapshotComparer.IsLegacyOpaquePolarType(field.PolarType)))
                SchemaJsonFile.WriteAtomic(schemaPath, ToJson(current));
            return;
        }

        string detail = SchemeSnapshotComparer.DescribeDifference(stored, current);
        throw new SchemeCompatibilityException(tablePath, schemaPath, detail);
    }

    private void ApplyStoredStorageCompatibility(SchemeSnapshot stored)
    {
        if (stored.Fields.Count != Fields.Count + (TombstonesEnabled ? 1 : 0))
            return;

        bool changed = false;
        for (int index = 0; index < Fields.Count; index++)
        {
            FieldScheme currentField = Fields[index];
            SchemeFieldSnapshot storedField = stored.Fields[index];

            if (currentField.ClrType != typeof(Guid) ||
                currentField.PolarType.Vid != PTypeEnumeration.guid)
                continue;

            bool legacyGuidStorage =
                string.Equals(storedField.PolarType, PTypeEnumeration.sstring.ToString(), StringComparison.Ordinal) ||
                SchemeSnapshotComparer.IsLegacyOpaquePolarType(storedField.PolarType);

            if (!legacyGuidStorage)
                continue;

            currentField.UseLegacyGuidStringStorage();
            changed = true;
        }

        if (changed)
        {
            RebuildPhysicalRecordType();
        }
    }

    private static SchemeSnapshot ReadStoredSnapshot(
        string json,
        string tablePath,
        string schemaPath)
    {
        try
        {
            return JsonSerializer.Deserialize<SchemeSnapshot>(json)
                ?? throw new JsonException("Stored scheme snapshot is empty.");
        }
        catch (JsonException ex)
        {
            throw new SchemeCompatibilityException(
                tablePath,
                schemaPath,
                $"Stored schema.json is not valid JSON: {ex.Message}");
        }
    }

    private static string ToJson(SchemeSnapshot snapshot)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        return JsonSerializer.Serialize(snapshot, options) + Environment.NewLine;
    }
}
