using System.Reflection;
using EFT.Hideout;
using EFT.InputSystem;
using HarmonyLib;
using SPTushonka.Reflection.Patching;
using static EFT.InputSystem.InputNode;

namespace ShoppingList.Client;

/// <summary>The hideout zooms on the same wheel input the list scrolls with, so zoom is held off while the list is open.</summary>
internal sealed class ScrollPatch : ModulePatch
{
    internal static bool Blocked;

    protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(HideoutScreenOverlay), nameof(HideoutScreenOverlay.TranslateCommand));

    [PatchPrefix]
    public static bool Prefix(ECommand command, ref ETranslateResult __result)
    {
        if (Blocked && command is ECommand.ScrollPrevious or ECommand.ScrollNext)
        {
            __result = ETranslateResult.Block;
            return false;
        }

        return true;
    }
}
