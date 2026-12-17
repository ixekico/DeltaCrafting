using DeltaCrafter.Core.L0;

namespace DeltaCrafter.Core.L1;

public readonly record struct CraftPlanMigrationResult(
    bool PlanChanged,
    bool SettingsChanged);

/// <summary>
/// 制造计划配置的单向版本迁移。迁移必须显式、幂等;不接受由更新版本写出的配置,
/// 避免旧程序以默认值覆盖它无法理解的新字段。
/// </summary>
public static class CraftPlanMigration
{
    public static CraftPlanMigrationResult Upgrade(
        CraftPlanConfig plan,
        AppSettings settings)
    {
        if (plan.SchemaVersion < 0
            || plan.SchemaVersion > CraftPlanConfig.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"不支持制造计划版本 {plan.SchemaVersion}，当前程序仅支持到 "
                + $"{CraftPlanConfig.CurrentSchemaVersion}。");
        }

        // 在任何迁移和写回前检查整份计划,避免同一设施执行两次或遗漏设施。
        if (plan.Facilities is null || plan.Facilities.Count != FacilityKeys.All.Length
            || plan.Facilities.Any(f => f is null || !Enum.IsDefined(f.Key) || !Enum.IsDefined(f.Mode)
                || f.ItemName is null || f.MatchName is null || f.CustomItemName is null || f.CustomMatchName is null)
            || plan.Facilities.DistinctBy(f => f.Key).Count() != FacilityKeys.All.Length)
            throw new InvalidDataException("plan.json 必须包含四个不同的设施及有效的制造模式和物品字段。");

        bool planChanged = false;
        if (plan.SchemaVersion < 2)
        {
            // v0.3.x 只有一个全局模式。升级时复制到每个设施,保持用户原有行为;
            // 之后各设施独立修改,不再保留双写兼容层。
            if (settings.LegacyGlobalCraftMode is { } legacyMode)
                foreach (var facility in plan.Facilities)
                    facility.Mode = legacyMode;
            planChanged = true;
        }

        if (plan.SchemaVersion < 3)
        {
            // 旧格式从未保存自定义历史,只能以升级当刻的现有物品作为初始记忆。
            // 之后利润推荐只改当前物品,不再覆盖这两个字段。
            foreach (var facility in plan.Facilities)
            {
                facility.CustomItemName = facility.ItemName;
                facility.CustomMatchName = facility.MatchName;
            }
            planChanged = true;
        }

        if (planChanged)
            plan.SchemaVersion = CraftPlanConfig.CurrentSchemaVersion;

        bool settingsChanged = settings.LegacyGlobalCraftMode is not null;
        settings.LegacyGlobalCraftMode = null;
        return new CraftPlanMigrationResult(planChanged, settingsChanged);
    }
}
