using DeltaCrafter.Core.L0;
using DeltaCrafter.Core.L1;
using DeltaCrafter.Core.L2;
using Xunit;

namespace DeltaCrafter.Core.Tests;

public class ScreenDecisionTests
{
    [Theory]
    [InlineData("领 取", "Collect")]
    [InlineData("中止", "Abort")]
    [InlineData("一键补齐", "Replenish")]
    [InlineData("生产", "Produce")]
    [InlineData("中止 领取", "Unknown")]
    [InlineData("生产补齐", "Unknown")]
    [InlineData("", "Unknown")]
    [InlineData("未识别", "Unknown")]
    public void Action_button_requires_one_unambiguous_action(string label, string expected)
    {
        var action = ScreenProbe.ClassifyAction(ScreenProbe.Normalize(label), new StateKeywords());
        Assert.Equal(expected, action.ToString());
    }

    [Theory]
    [InlineData("医疗箱\n05:23:75", FacilityPhase.Unknown)]
    [InlineData("医疗箱\n剩 余 时 间 07 75 52", FacilityPhase.Unknown)]
    [InlineData("医疗箱\n04：03℃8", FacilityPhase.Crafting)]
    [InlineData("医疗箱", FacilityPhase.ReadyToCollect)]
    [InlineData("空 闲 中", FacilityPhase.Idle)]
    [InlineData("", FacilityPhase.Unknown)]
    public void Slot_state_distinguishes_unreadable_time_from_completion(string raw, FacilityPhase phase)
    {
        var obs = CollectFlow.Classify(raw, new StateKeywords());
        Assert.Equal(phase, obs.Phase);
        if (phase == FacilityPhase.Crafting)
        {
            Assert.Equal("医疗箱", obs.ItemName);
            Assert.Equal(new TimeSpan(4, 3, 8), obs.Remaining);
        }
    }

    [Fact]
    public void Cancellation_prevents_input_before_any_native_call()
    {
        var input = new InputBrick();
        var cancelled = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => input.ClickAt(0, 0, 0, cancelled));
        Assert.Throws<OperationCanceledException>(() => input.ScrollAt(0, 0, 0, -1, cancelled));
        Assert.Throws<OperationCanceledException>(() => input.PressEscape(0, cancelled));
        Assert.Throws<OperationCanceledException>(() => input.PressTab(0, cancelled));
        Assert.Throws<StepFailedException>(() => GameWindowBrick.RequireForeground(0));
    }
}
