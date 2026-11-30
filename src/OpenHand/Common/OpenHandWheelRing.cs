namespace OpenHand.Common;

/// <summary>
/// Pure decision logic for the Open Hand wheel ring. The vanilla ring (verified
/// against Vintage Story 1.23.0-pre.2 HudHotbar.moveToHotbarSlot) spans hotbar
/// slots 0-9 plus the skill slot while it is occupied, which sits between slot
/// 9 and slot 0. Since 1.23 the skill slot is active slot number -1 (hotbar
/// inventory index 10 — PlayerInventoryManager.GetHotbarSlotIndex maps -1 to
/// 10 and -2 to the offhand at 11); the offhand is never part of the wheel.
/// When wheel entry is enabled, Open Hand sits immediately before slot 0.
/// </summary>
public static class OpenHandWheelRing
{
    /// <summary>The skill slot's <c>ActiveHotbarSlotNumber</c> (1.23+; it was 10 in 1.22).</summary>
    public const int SkillSlotNumber = -1;

    public enum WheelAction
    {
        /// <summary>Let the event pass through to vanilla handling.</summary>
        None,

        /// <summary>Select Open Hand.</summary>
        Enter,

        /// <summary>Leave Open Hand and select <see cref="WheelDecision.Destination" />.</summary>
        ExitToSlot
    }

    public readonly record struct WheelDecision(WheelAction Action, int Destination);

    /// <param name="isSelected">Whether Open Hand is currently selected.</param>
    /// <param name="activeSlot">The current physical active hotbar slot number.</param>
    /// <param name="skillOccupied">Whether the skill slot (hotbar inventory index 10) holds an item.</param>
    /// <param name="backpackMode">Whether the vanilla backpack-mode key is held.</param>
    /// <param name="wheelDelta">The wheel delta vanilla's hotbar acts on; negative scrolls forward down the ring.</param>
    /// <param name="allowEntry">Whether scrolling may enter Open Hand; does not prevent wheel exit.</param>
    public static WheelDecision Resolve(
        bool isSelected,
        int activeSlot,
        bool skillOccupied,
        bool backpackMode,
        int wheelDelta,
        bool allowEntry = true)
    {
        if (backpackMode || wheelDelta == 0)
        {
            return new(WheelAction.None, activeSlot);
        }

        if (isSelected)
        {
            int destination = wheelDelta < 0
                ? 0
                : skillOccupied
                    ? SkillSlotNumber
                    : OpenHandSelectionState.PhysicalHotbarSlots - 1;
            return new(WheelAction.ExitToSlot, destination);
        }

        if (!allowEntry)
        {
            return new(WheelAction.None, activeSlot);
        }

        bool entersFromLastSlot = activeSlot == OpenHandSelectionState.PhysicalHotbarSlots - 1 &&
                                  wheelDelta < 0 &&
                                  !skillOccupied;
        bool entersFromSkill = skillOccupied && activeSlot == SkillSlotNumber && wheelDelta < 0;
        bool entersFromFirstSlot = activeSlot == 0 && wheelDelta > 0;
        if (entersFromLastSlot || entersFromSkill || entersFromFirstSlot)
        {
            return new(WheelAction.Enter, activeSlot);
        }

        return new(WheelAction.None, activeSlot);
    }
}