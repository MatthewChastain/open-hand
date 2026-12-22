using System.Runtime.CompilerServices;
using OpenHand.Client;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

internal static class IndicatorClickTests
{
    internal static void Run()
    {
        // These overlays are always open and cover the indicator cell, so the
        // click guard must ignore them or the indicator can never be clicked.
        foreach (Type overlay in new[] { typeof(HudMouseTools), typeof(HudStatbar), typeof(HudHotbar) })
        {
            TestFakes.Require(!OpenHandClientController.CanOwnIndicatorClick(Uninitialized(overlay)),
                $"{overlay.Name} must not block indicator clicks");
        }

        var dialog = (StubDialog)Uninitialized(typeof(StubDialog));
        dialog.Opened = true;
        TestFakes.Require(OpenHandClientController.CanOwnIndicatorClick(dialog),
            "an open dialog keeps the clicks inside its bounds");
        dialog.Opened = false;
        TestFakes.Require(!OpenHandClientController.CanOwnIndicatorClick(dialog),
            "a closed dialog must not block indicator clicks");
    }

    private static GuiDialog Uninitialized(Type type) => (GuiDialog)RuntimeHelpers.GetUninitializedObject(type);

    private sealed class StubDialog(ICoreClientAPI capi) : GuiDialog(capi)
    {
        internal bool Opened;

        public override string ToggleKeyCombinationCode => null!;

        public override bool IsOpened() => Opened;
    }
}
