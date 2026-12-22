using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace OpenHand.Patches;

internal static class HotbarCenteringTranspiler
{
    private const string HudHotbarTypeName = "Vintagestory.Client.NoObf.HudHotbar";

    // Installed VS 1.23.0-pre.2 OnRenderGUI: the initial shouldRecompose
    // branch joins before renderGear (the `temporalStabilityEnabled` load);
    // the prepare hook goes exactly there, so it runs AFTER vanilla's rebuild
    // on every frame. Match semantic operands, never IL offsets or local
    // numbers.
    //
    // The mission-skill renderer needs no adjustment since 1.23: vanilla
    // renders it (and its active highlight) at `skillSlotBounds`, a sibling of
    // the offhand cell parented into the hotbar root, and ElementBounds
    // resolves renderX through the parent chain on every read — so the
    // centering shift on the root carries the skill icon along. (1.22 drew it
    // at a screen-centered constant, which is why this transpiler used to
    // rewrite its X argument; doing that now would shift it twice.) Centering
    // stays off unless the skill render still reads that field, so a future
    // return to fixed screen coordinates cannot strand the icon in the old
    // position under a shifted bar.
    internal static List<CodeInstruction> Rewrite(
        List<CodeInstruction> original, MethodInfo prepare, out bool supported)
    {
        supported = false;
        int existingPrepare = original.FindIndex(c => c.opcode == OpCodes.Call && Equals(c.operand, prepare));
        if (existingPrepare >= 0)
        {
            // A duplicate registration must not insert the hook twice.
            supported = existingPrepare > 0 &&
                        original.Count(c => Equals(c.operand, prepare)) == 1 &&
                        original[existingPrepare - 1].opcode == OpCodes.Ldarg_0;
            return original;
        }

        MethodInfo? skillRender = typeof(ISkillItemRenderer).GetMethod(nameof(ISkillItemRenderer.Render));
        int hook = -1;
        int skill = -1;
        int hookCount = 0;
        int skillCount = 0;
        for (int i = 0; i < original.Count; i++)
        {
            if (original[i].opcode == OpCodes.Callvirt && Equals(original[i].operand, skillRender))
            {
                skill = i;
                skillCount++;
            }
            if (i + 9 >= original.Count) continue;
            if (original[i].opcode == OpCodes.Ldarg_0 &&
                IsField(original[i + 1], OpCodes.Ldfld, "shouldRecompose", typeof(bool)) &&
                (original[i + 2].opcode == OpCodes.Brfalse || original[i + 2].opcode == OpCodes.Brfalse_S) &&
                original[i + 2].operand is Label target &&
                original[i + 3].opcode == OpCodes.Ldarg_0 &&
                original[i + 4].opcode == OpCodes.Call &&
                original[i + 4].operand is MethodInfo method &&
                method.DeclaringType?.FullName == HudHotbarTypeName &&
                method.Name == "ComposeGuis" && method.GetParameters().Length == 0 &&
                original[i + 5].opcode == OpCodes.Ldarg_0 &&
                original[i + 6].opcode == OpCodes.Ldc_I4_0 &&
                IsField(original[i + 7], OpCodes.Stfld, "shouldRecompose", typeof(bool)) &&
                original[i + 8].opcode == OpCodes.Ldarg_0 &&
                original[i + 8].labels.Contains(target) &&
                IsField(original[i + 9], OpCodes.Ldfld, "temporalStabilityEnabled", typeof(bool)))
            {
                hook = i + 8;
                hookCount++;
            }
        }

        if (hookCount != 1 || skillCount != 1 || skill <= hook ||
            !SkillFollowsHotbarBounds(original, hook, skill) ||
            original.Take(hook + 1).Any(c => c.blocks.Count != 0))
            return original;

        // Clone before moving labels so failure never partially mutates the
        // instruction stream supplied by Harmony or an earlier transpiler.
        List<CodeInstruction> result = new(original.Count + 2);
        for (int i = 0; i < original.Count; i++)
        {
            CodeInstruction instruction = new(original[i]);
            if (i == hook)
            {
                CodeInstruction loadInstance = new(OpCodes.Ldarg_0);
                loadInstance.labels.AddRange(instruction.labels);
                instruction.labels.Clear();
                result.Add(loadInstance);
                result.Add(new CodeInstruction(OpCodes.Call, prepare));
            }
            result.Add(instruction);
        }
        supported = true;
        return result;
    }

    // The skill render's coordinates must come from the hotbar-parented
    // skillSlotBounds (both X and Y are read from it in 1.23.0-pre.2).
    private static bool SkillFollowsHotbarBounds(List<CodeInstruction> original, int hook, int skill)
    {
        int loads = 0;
        for (int i = hook + 1; i < skill; i++)
        {
            if (IsField(original[i], OpCodes.Ldfld, "skillSlotBounds", typeof(ElementBounds))) loads++;
        }
        return loads >= 2;
    }

    private static bool IsField(CodeInstruction instruction, OpCode opcode, string name, Type fieldType) =>
        instruction.opcode == opcode && instruction.operand is FieldInfo field &&
        field.DeclaringType?.FullName == HudHotbarTypeName &&
        field.FieldType == fieldType && field.Name == name;
}
