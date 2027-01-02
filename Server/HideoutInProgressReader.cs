using System.Collections;
using System.Reflection;
using HarmonyLib;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;

namespace ShoppingList;

/// <summary>
/// Items already donated with HideoutInProgress count toward an upgrade, so they are subtracted from what is missing.
/// Read by reflection so the mod works the same when HideoutInProgress is not installed.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class HideoutInProgressReader
{
    // Harmony searches every loaded type by name, so the lookups run once
    private readonly Lazy<(FieldInfo? helper, MethodInfo? getData, PropertyInfo? progresses)> _members = new(() => (
        AccessTools.TypeByName("HideoutInProgress.Server.StartUpgradePatch") is { } patch ? AccessTools.Field(patch, "ProfileDataHelper") : null,
        AccessTools.TypeByName("HideoutInProgress.Server.ProfileDataHelper") is { } helper ? AccessTools.Method(helper, "GetProfileData") : null,
        AccessTools.TypeByName("HideoutInProgress.Server.ProfileData") is { } data ? AccessTools.Property(data, "AreaProgresses") : null));

    public Dictionary<int, Dictionary<string, int>> GetDonations(MongoId profileId)
    {
        var result = new Dictionary<int, Dictionary<string, int>>();
        try
        {
            var (helperField, getData, areaProgresses) = _members.Value;
            if (helperField?.GetValue(null) is not { } helper || areaProgresses?.GetValue(getData?.Invoke(helper, [profileId])) is not IDictionary progresses)
            {
                return result;
            }

            foreach (DictionaryEntry entry in progresses)
            {
                if (entry.Value is Dictionary<string, int> donated)
                {
                    result[Convert.ToInt32(entry.Key)] = new Dictionary<string, int>(donated, StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch
        {
            // HideoutInProgress changed shape; planning without donations is still correct, just less helpful
        }

        return result;
    }
}
