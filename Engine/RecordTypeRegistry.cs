using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;

namespace SkyrimPatcherMcp.Engine;

public sealed class RecordKind(
    string name,
    string[] aliases,
    Func<ISkyrimModGetter, IEnumerable<IMajorRecordGetter>> records,
    Type getterInterface,
    Type translationMaskType,
    Func<ISkyrimMod, IMajorRecordGetter, IMajorRecord> getOrAddAsOverride,
    Action<IMajorRecord, IMajorRecordGetter, object?> deepCopyIn,
    bool requiresSensitiveWriteOptIn = false)
{
    public string Name { get; } = name;
    public string[] Aliases { get; } = aliases;
    public Func<ISkyrimModGetter, IEnumerable<IMajorRecordGetter>> Records { get; } = records;
    public Type GetterInterface { get; } = getterInterface;
    public Type TranslationMaskType { get; } = translationMaskType;
    public bool RequiresSensitiveWriteOptIn { get; } = requiresSensitiveWriteOptIn;

    public void EnsureWritable(string tool, IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        if (RequiresSensitiveWriteOptIn && allowSensitiveWritesFor?.Contains(Name) != true)
        {
            throw new ToolInputException("sensitive_write_requires_opt_in",
                $"{Name} records require explicit write opt-in; add {Name} to allowSensitiveWritesFor to use {tool} on them.");
        }
    }

    public IMajorRecord GetOrAddAsOverride(
        ISkyrimMod mod,
        IMajorRecordGetter record,
        IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        EnsureWritable("patch-writing tools", allowSensitiveWritesFor);
        return getOrAddAsOverride(mod, record);
    }

    public void DeepCopyIn(
        IMajorRecord target,
        IMajorRecordGetter source,
        object? mask,
        IReadOnlySet<string>? allowSensitiveWritesFor = null)
    {
        EnsureWritable("patch-writing tools", allowSensitiveWritesFor);
        deepCopyIn(target, source, mask);
    }
}

/// <summary>
/// Curated set of the top-level record groups modders actually patch.
/// Cell/worldspace records are deliberately excluded (they need deep traversal).
/// </summary>
public static class RecordTypeRegistry
{
    public static readonly IReadOnlyList<RecordKind> All =
    [
        new("Weapon", ["weapons", "weap"],
            m => m.Weapons, typeof(IWeaponGetter), typeof(Weapon.TranslationMask),
            (mod, r) => mod.Weapons.GetOrAddAsOverride((IWeaponGetter)r),
            (t, s, m) => ((Weapon)t).DeepCopyIn((IWeaponGetter)s, (Weapon.TranslationMask?)m)),
        new("Armor", ["armors", "armo"],
            m => m.Armors, typeof(IArmorGetter), typeof(Armor.TranslationMask),
            (mod, r) => mod.Armors.GetOrAddAsOverride((IArmorGetter)r),
            (t, s, m) => ((Armor)t).DeepCopyIn((IArmorGetter)s, (Armor.TranslationMask?)m)),
        new("Npc", ["npcs", "actor", "actors", "npc_"],
            m => m.Npcs, typeof(INpcGetter), typeof(Npc.TranslationMask),
            (mod, r) => mod.Npcs.GetOrAddAsOverride((INpcGetter)r),
            (t, s, m) => ((Npc)t).DeepCopyIn((INpcGetter)s, (Npc.TranslationMask?)m)),
        new("Race", ["races"],
            m => m.Races, typeof(IRaceGetter), typeof(Race.TranslationMask),
            (mod, r) => mod.Races.GetOrAddAsOverride((IRaceGetter)r),
            (t, s, m) => ((Race)t).DeepCopyIn((IRaceGetter)s, (Race.TranslationMask?)m)),
        new("Spell", ["spells", "spel"],
            m => m.Spells, typeof(ISpellGetter), typeof(Spell.TranslationMask),
            (mod, r) => mod.Spells.GetOrAddAsOverride((ISpellGetter)r),
            (t, s, m) => ((Spell)t).DeepCopyIn((ISpellGetter)s, (Spell.TranslationMask?)m)),
        new("Perk", ["perks"],
            m => m.Perks, typeof(IPerkGetter), typeof(Perk.TranslationMask),
            (mod, r) => mod.Perks.GetOrAddAsOverride((IPerkGetter)r),
            (t, s, m) => ((Perk)t).DeepCopyIn((IPerkGetter)s, (Perk.TranslationMask?)m)),
        new("Book", ["books"],
            m => m.Books, typeof(IBookGetter), typeof(Book.TranslationMask),
            (mod, r) => mod.Books.GetOrAddAsOverride((IBookGetter)r),
            (t, s, m) => ((Book)t).DeepCopyIn((IBookGetter)s, (Book.TranslationMask?)m)),
        new("Ingestible", ["potion", "potions", "alch", "ingestibles"],
            m => m.Ingestibles, typeof(IIngestibleGetter), typeof(Ingestible.TranslationMask),
            (mod, r) => mod.Ingestibles.GetOrAddAsOverride((IIngestibleGetter)r),
            (t, s, m) => ((Ingestible)t).DeepCopyIn((IIngestibleGetter)s, (Ingestible.TranslationMask?)m)),
        new("Ingredient", ["ingredients", "ingr"],
            m => m.Ingredients, typeof(IIngredientGetter), typeof(Ingredient.TranslationMask),
            (mod, r) => mod.Ingredients.GetOrAddAsOverride((IIngredientGetter)r),
            (t, s, m) => ((Ingredient)t).DeepCopyIn((IIngredientGetter)s, (Ingredient.TranslationMask?)m)),
        new("MiscItem", ["misc", "miscitems"],
            m => m.MiscItems, typeof(IMiscItemGetter), typeof(MiscItem.TranslationMask),
            (mod, r) => mod.MiscItems.GetOrAddAsOverride((IMiscItemGetter)r),
            (t, s, m) => ((MiscItem)t).DeepCopyIn((IMiscItemGetter)s, (MiscItem.TranslationMask?)m)),
        new("Ammunition", ["ammo", "ammunitions"],
            m => m.Ammunitions, typeof(IAmmunitionGetter), typeof(Ammunition.TranslationMask),
            (mod, r) => mod.Ammunitions.GetOrAddAsOverride((IAmmunitionGetter)r),
            (t, s, m) => ((Ammunition)t).DeepCopyIn((IAmmunitionGetter)s, (Ammunition.TranslationMask?)m)),
        new("Container", ["containers", "cont"],
            m => m.Containers, typeof(IContainerGetter), typeof(Container.TranslationMask),
            (mod, r) => mod.Containers.GetOrAddAsOverride((IContainerGetter)r),
            (t, s, m) => ((Container)t).DeepCopyIn((IContainerGetter)s, (Container.TranslationMask?)m)),
        new("Faction", ["factions", "fact"],
            m => m.Factions, typeof(IFactionGetter), typeof(Faction.TranslationMask),
            (mod, r) => mod.Factions.GetOrAddAsOverride((IFactionGetter)r),
            (t, s, m) => ((Faction)t).DeepCopyIn((IFactionGetter)s, (Faction.TranslationMask?)m)),
        new("Keyword", ["keywords", "kywd"],
            m => m.Keywords, typeof(IKeywordGetter), typeof(Keyword.TranslationMask),
            (mod, r) => mod.Keywords.GetOrAddAsOverride((IKeywordGetter)r),
            (t, s, m) => ((Keyword)t).DeepCopyIn((IKeywordGetter)s, (Keyword.TranslationMask?)m)),
        new("LeveledItem", ["leveledlist", "leveledlists", "lvli", "leveleditems"],
            m => m.LeveledItems, typeof(ILeveledItemGetter), typeof(LeveledItem.TranslationMask),
            (mod, r) => mod.LeveledItems.GetOrAddAsOverride((ILeveledItemGetter)r),
            (t, s, m) => ((LeveledItem)t).DeepCopyIn((ILeveledItemGetter)s, (LeveledItem.TranslationMask?)m)),
        new("LeveledNpc", ["lvln", "levelednpcs"],
            m => m.LeveledNpcs, typeof(ILeveledNpcGetter), typeof(LeveledNpc.TranslationMask),
            (mod, r) => mod.LeveledNpcs.GetOrAddAsOverride((ILeveledNpcGetter)r),
            (t, s, m) => ((LeveledNpc)t).DeepCopyIn((ILeveledNpcGetter)s, (LeveledNpc.TranslationMask?)m)),
        new("MagicEffect", ["mgef", "magiceffects"],
            m => m.MagicEffects, typeof(IMagicEffectGetter), typeof(MagicEffect.TranslationMask),
            (mod, r) => mod.MagicEffects.GetOrAddAsOverride((IMagicEffectGetter)r),
            (t, s, m) => ((MagicEffect)t).DeepCopyIn((IMagicEffectGetter)s, (MagicEffect.TranslationMask?)m)),
        new("ObjectEffect", ["enchantment", "enchantments", "ench", "objecteffects"],
            m => m.ObjectEffects, typeof(IObjectEffectGetter), typeof(ObjectEffect.TranslationMask),
            (mod, r) => mod.ObjectEffects.GetOrAddAsOverride((IObjectEffectGetter)r),
            (t, s, m) => ((ObjectEffect)t).DeepCopyIn((IObjectEffectGetter)s, (ObjectEffect.TranslationMask?)m)),
        new("Quest", ["quests", "qust"],
            m => m.Quests, typeof(IQuestGetter), typeof(Quest.TranslationMask),
            (mod, r) => mod.Quests.GetOrAddAsOverride((IQuestGetter)r),
            (t, s, m) => ((Quest)t).DeepCopyIn((IQuestGetter)s, (Quest.TranslationMask?)m)),
        new("Light", ["lights", "ligh"],
            m => m.Lights, typeof(ILightGetter), typeof(Light.TranslationMask),
            (mod, r) => mod.Lights.GetOrAddAsOverride((ILightGetter)r),
            (t, s, m) => ((Light)t).DeepCopyIn((ILightGetter)s, (Light.TranslationMask?)m)),
        new("Outfit", ["outfits", "otft"],
            m => m.Outfits, typeof(IOutfitGetter), typeof(Outfit.TranslationMask),
            (mod, r) => mod.Outfits.GetOrAddAsOverride((IOutfitGetter)r),
            (t, s, m) => ((Outfit)t).DeepCopyIn((IOutfitGetter)s, (Outfit.TranslationMask?)m)),
        new("VoiceType", ["voice", "voices", "vtyp", "voicetype", "voicetypes"],
            m => m.VoiceTypes, typeof(IVoiceTypeGetter), typeof(VoiceType.TranslationMask),
            (mod, r) => mod.VoiceTypes.GetOrAddAsOverride((IVoiceTypeGetter)r),
            (t, s, m) => ((VoiceType)t).DeepCopyIn((IVoiceTypeGetter)s, (VoiceType.TranslationMask?)m),
            requiresSensitiveWriteOptIn: true),
        new("Package", ["packages", "pack", "aiPackage", "aiPackages"],
            m => m.Packages, typeof(IPackageGetter), typeof(Package.TranslationMask),
            (mod, r) => mod.Packages.GetOrAddAsOverride((IPackageGetter)r),
            (t, s, m) => ((Package)t).DeepCopyIn((IPackageGetter)s, (Package.TranslationMask?)m),
            requiresSensitiveWriteOptIn: true),
        new("HeadPart", ["headparts", "headpart", "hdpt"],
            m => m.HeadParts, typeof(IHeadPartGetter), typeof(HeadPart.TranslationMask),
            (mod, r) => mod.HeadParts.GetOrAddAsOverride((IHeadPartGetter)r),
            (t, s, m) => ((HeadPart)t).DeepCopyIn((IHeadPartGetter)s, (HeadPart.TranslationMask?)m),
            requiresSensitiveWriteOptIn: true),
        new("ColorRecord", ["color", "colors", "clfm", "colorrecord", "colorrecords"],
            m => m.Colors, typeof(IColorRecordGetter), typeof(ColorRecord.TranslationMask),
            (mod, r) => mod.Colors.GetOrAddAsOverride((IColorRecordGetter)r),
            (t, s, m) => ((ColorRecord)t).DeepCopyIn((IColorRecordGetter)s, (ColorRecord.TranslationMask?)m),
            requiresSensitiveWriteOptIn: true),
        new("Class", ["classes", "clas"],
            m => m.Classes, typeof(IClassGetter), typeof(Class.TranslationMask),
            (mod, r) => mod.Classes.GetOrAddAsOverride((IClassGetter)r),
            (t, s, m) => ((Class)t).DeepCopyIn((IClassGetter)s, (Class.TranslationMask?)m),
            requiresSensitiveWriteOptIn: true),
        new("ConstructibleObject", ["cobj", "recipe", "recipes", "constructibleobjects"],
            m => m.ConstructibleObjects, typeof(IConstructibleObjectGetter), typeof(ConstructibleObject.TranslationMask),
            (mod, r) => mod.ConstructibleObjects.GetOrAddAsOverride((IConstructibleObjectGetter)r),
            (t, s, m) => ((ConstructibleObject)t).DeepCopyIn((IConstructibleObjectGetter)s, (ConstructibleObject.TranslationMask?)m)),
        new("FormList", ["flst", "formlists"],
            m => m.FormLists, typeof(IFormListGetter), typeof(FormList.TranslationMask),
            (mod, r) => mod.FormLists.GetOrAddAsOverride((IFormListGetter)r),
            (t, s, m) => ((FormList)t).DeepCopyIn((IFormListGetter)s, (FormList.TranslationMask?)m)),
    ];

    private static readonly Dictionary<string, RecordKind> Lookup = BuildLookup();

    private static Dictionary<string, RecordKind> BuildLookup()
    {
        var lookup = new Dictionary<string, RecordKind>(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in All)
        {
            lookup[kind.Name] = kind;
            foreach (var alias in kind.Aliases) lookup[alias] = kind;
        }

        return lookup;
    }

    public static RecordKind Resolve(string input)
    {
        if (Lookup.TryGetValue(input.Trim(), out var kind)) return kind;

        throw new ToolInputException("unknown_record_type",
            $"Unknown record type '{input}'. Supported: " +
            string.Join(", ", All.Select(k => k.Name)) + ". See list_record_types for aliases.");
    }
}
