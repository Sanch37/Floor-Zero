using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

// The live catalog contains installed providers. Workshop search results and
// temporary bindings used to position unskinned monsters never enter it.
internal static class MonsterSkins
{
    private static Reader? _reader;
    private static bool _warned;

    // The compatibility report checks signatures without initializing the
    // other mod's service or asking it to load any visual resources.
    internal static bool Supports(Assembly mod)
    {
        try { _ = new Reader(mod); return true; }
        catch (Exception) { return false; }
    }

    internal static bool Available
    {
        get
        {
            try
            {
                if (_reader == null)
                {
                    var mod = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => a.GetName().Name == "Gurio.SkinChanger");
                    if (mod == null) return false;
                    _reader = new Reader(mod);
                }
                return _reader.Ready;
            }
            catch (Exception ex) { Warn(ex); return false; }
        }
    }

    internal static bool HasSkin(MonsterModel monster)
    {
        try { return Available && _reader!.HasSkin(monster); }
        catch (Exception ex) { Warn(ex); return false; }
    }

    private static void Warn(Exception ex)
    {
        if (_warned) return;
        _warned = true;
        Plugin.Log.Warn("无法读取皮肤切换器的怪物外观目录 " + ex.GetBaseException().Message);
    }

    private sealed class Reader
    {
        private readonly PropertyInfo _catalog, _options;
        private readonly MethodInfo _find;
        private readonly OptionReader _option;

        internal Reader(Assembly mod)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var controls = mod.GetType("STS2SkinChanger.Ui.ContextualSkinControls", true)!;
            var service = mod.GetType("STS2SkinChanger.Core.SkinService", true)!;
            var group = mod.GetType("STS2SkinChanger.Catalog.SkinGroup", true)!;
            _option = new OptionReader(mod.GetType("STS2SkinChanger.Catalog.SkinOption", true)!);
            _catalog = service.GetProperty("Catalog", flags) ?? throw new MissingMemberException(service.Name, "Catalog");
            _find = controls.GetMethod("FindGroup", flags, null, [typeof(string), typeof(string)], null)
                ?? throw new MissingMethodException(controls.Name, "FindGroup");
            _options = group.GetProperty("Options") ?? throw new MissingMemberException(group.Name, "Options");
            if (_find.ReturnType != group || _catalog.GetMethod == null || _options.GetMethod == null ||
                !typeof(IEnumerable).IsAssignableFrom(_options.PropertyType))
                throw new InvalidOperationException(Lang.Text("外观分组接口已变化"));
        }

        internal bool Ready => _catalog.GetValue(null) != null;

        internal bool HasSkin(MonsterModel monster)
        {
            // Use the same resolver as the bestiary, including aliases for
            // shared models such as the millipede segments and crab claws.
            var group = _find.Invoke(null, [monster.Id.Entry, monster.GetType().Name]);
            return group != null && _options.GetValue(group) is IEnumerable options &&
                options.Cast<object>().Any(_option.IsReplacement);
        }
    }

    private sealed class OptionReader(Type type)
    {
        private readonly PropertyInfo _id = Property(type, "Id"), _assets = Property(type, "Assets"),
            _runtime = Property(type, "IsRuntimeProvider"), _parts = Property(type, "IsBaselinePartOverride"),
            _text = Property(type, "IsTextOnly"), _icon = Property(type, "IsCharacterIconOnly"),
            _fallback = Property(type, "IsMerchantVariantFallback");

        private static PropertyInfo Property(Type type, string name)
        {
            var value = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (value?.GetMethod == null || (name == "Assets"
                ? !typeof(IEnumerable).IsAssignableFrom(value.PropertyType)
                : value.PropertyType != (name == "Id" ? typeof(string) : typeof(bool))))
                throw new MissingMemberException(type.Name, name);
            return value;
        }

        internal bool IsReplacement(object? item)
        {
            if (item == null || _id.GetValue(item) is not string id || string.IsNullOrWhiteSpace(id) ||
                id is "__base__" or "__monster_category__" or "__workshop__" || _text.GetValue(item) is true ||
                _icon.GetValue(item) is true || _fallback.GetValue(item) is true) return false;
            // DLL-driven models and partial replacements can have no PCK
            // assets. A disabled priority still allows manual selection.
            return _runtime.GetValue(item) is true || _parts.GetValue(item) is true ||
                (_assets.GetValue(item) is IEnumerable assets && assets.Cast<object>().Any());
        }
    }
}
