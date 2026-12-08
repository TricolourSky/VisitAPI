using System;
using System.Reflection;
using Comfort.Common;
using EFT.EnvironmentEffect;
using HarmonyLib;

namespace VisitAPI.Native;

public static class SharedSlots
{
    static readonly FieldInfo EnvField = AccessTools.Field(typeof(EnvironmentManagerBase), "_instance");
    static EnvironmentManager _env;
    static LevelSettings _level;

    public static void Remember()
    {
        _env = EnvironmentManager.Instance;
        _level = Singleton<LevelSettings>.Instantiated ? Singleton<LevelSettings>.Instance : null;
    }

    public static void Restore()
    {
        try
        {
            if (_level != null && Singleton<LevelSettings>.Instance != _level) Singleton<LevelSettings>.Create(_level);
            if (_env != null && EnvironmentManager.Instance == null) EnvField.SetValue(null, _env);
        }
        catch (Exception e) { Plugin.Log.LogWarning("[narrate] Failed to put back the environment manager / level settings after the visit: " + e.Message); }
    }
}
