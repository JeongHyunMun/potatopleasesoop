using HarmonyLib;
using Il2CppPotatoPeeler;

namespace PotatoDonation
{
    // 대왕감자 규칙 (DonationCrates.CurrentGiant 하나에만 적용된다. 다른 감자는 그대로).
    // - 깎는 기계에 넣을 수 없다: PotatoPeelMachine.CanSwallow / CanPassThrough → false
    // - 감자 청소기로 빨아들일 수 없다 (빨아들이면 깎인 상태로 나오므로 손 깎기 규칙을 피하게 된다): PotatoCollector.Absorb → false
    // - 강아지가 물어 가서 깎지 못한다: PuppyCompanion.IsFree → false
    // - 채소주문 물건(후원 채소·대왕감자)을 깎는 동안 칼을 바꿀 수 없다: PeelToolLoadout.TrySelect / ApplySelected 건너뜀 (처음 칼은 DonationCrates가 고정)
    // - 숨은 물건(편지·열쇠 등)이 심기지 않는다. 깊이 파서 물건을 찾을 필요 없이 깎기만 하면 된다. 썩은 부분은 그대로 생길 수 있다.
    //   게임은 감자를 잡을 때(PeelSession.AttachPotato) 대기 중인 물건(PeelSession.PlantInNextPotato)을 그 감자에 심는다.
    //   대왕감자일 때는 예약을 잠깐 비웠다가 되돌려서, 예약된 편지는 다음 일반 감자에 그대로 들어간다.
    //   그 밖의 경로로 심기는 물건(PotatoHiddenItem.Plant)도 대왕감자에는 막는다.
    // - 숨은 물건(편지·열쇠 등)이 심기지 않는다: PeelSession.BindHiddenItem 건너뜀. 심으려던 물건은 다음 일반 감자에 들어간다.
    // 황금손 제외는 Effects.IsRawPotato에서 처리한다.

    [HarmonyPatch(typeof(PotatoPeelMachine), nameof(PotatoPeelMachine.CanSwallow))]
    internal static class GiantNoMachineSwallow
    {
        private static void Postfix(PotatoInstance potato, ref bool __result) { if (DonationCrates.IsGiant(potato)) __result = false; }
    }

    [HarmonyPatch(typeof(PotatoPeelMachine), nameof(PotatoPeelMachine.CanPassThrough))]
    internal static class GiantNoMachinePassThrough
    {
        private static void Postfix(PotatoInstance potato, ref bool __result) { if (DonationCrates.IsGiant(potato)) __result = false; }
    }

    [HarmonyPatch(typeof(PotatoCollector), nameof(PotatoCollector.Absorb))]
    internal static class GiantNoVacuum
    {
        private static bool Prefix(PotatoInstance potato, ref bool __result)
        {
            if (!DonationCrates.IsGiant(potato)) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(PuppyCompanion), nameof(PuppyCompanion.IsFree))]
    internal static class GiantNoPuppy
    {
        private static void Postfix(PotatoInstance p, ref bool __result) { if (DonationCrates.IsGiant(p)) __result = false; }
    }

    [HarmonyPatch(typeof(PeelToolLoadout), nameof(PeelToolLoadout.TrySelect))]
    internal static class GiantNoKnifeSwitch
    {
        private static bool Prefix(ref bool __result)
        {
            if (!DonationCrates.OrderPeeling) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(PeelSession), nameof(PeelSession.AttachPotato))]
    internal static class GiantNoPlantedExtras
    {
        internal struct Saved { public bool Active; public HiddenItemDefinition Item; }

        private static void Prefix(PotatoInstance potato, out Saved __state)
        {
            __state = default;
            if (!DonationCrates.IsGiant(potato)) return;
            __state = new Saved { Active = true, Item = PeelSession.PlantInNextPotato };
            PeelSession.PlantInNextPotato = null;
        }

        private static void Postfix(Saved __state)
        {
            if (!__state.Active) return;
            // 예약을 되돌린다. 그 사이에 게임이 새 예약을 넣었으면 그것을 남긴다.
            if (PeelSession.PlantInNextPotato == null) PeelSession.PlantInNextPotato = __state.Item;
        }
    }
    [HarmonyPatch(typeof(PotatoHiddenItem), nameof(PotatoHiddenItem.Plant))]
    internal static class GiantNoHiddenItem
    {
        // 심지 않으면 IsPlanted가 false로 남고, 게임(BindHiddenItem)이 이 감자의 숨은 물건을 비운다.
        private static bool Prefix(PotatoHiddenItem __instance) => !DonationCrates.IsGiant(__instance.GetComponent<PotatoInstance>());
    }
    [HarmonyPatch(typeof(PeelToolLoadout), nameof(PeelToolLoadout.ApplySelected))]
    internal static class GiantNoKnifeApply
    {
        private static bool Prefix() => !DonationCrates.OrderPeeling;
    }

    // 채소주문 물건을 깎는 동안 패시브 스킬(깎기 스킬)을 레벨 0으로 보이게 한다.
    // UpgradeManager.ApplyAll과 GetCurrentValue가 모두 GetLevel을 거치므로 여기만 막으면 깎기 설정이 기본값이 된다.
    // 상점·이동 속도·기계 등 깎기와 관계없는 업그레이드는 건드리지 않는다.
    internal static class PassiveLock
    {
        public static bool Active;
        // UpgradeId: AutoRotate=0, BladeWidth=1, Stamina=2, AutoHold=4, PeelThreshold=5, SecondKnife=6, PolePeel=7, TremorTreatment=15, MusclePeel=25
        private static readonly UpgradeId[] Skills =
        {
            UpgradeId.AutoRotate, UpgradeId.BladeWidth, UpgradeId.Stamina, UpgradeId.AutoHold, UpgradeId.PeelThreshold,
            UpgradeId.SecondKnife, UpgradeId.PolePeel, UpgradeId.TremorTreatment, UpgradeId.MusclePeel
        };
        public static bool Suppresses(UpgradeId id) { foreach (var s in Skills) if (s == id) return true; return false; }
    }

    [HarmonyPatch(typeof(UpgradeManager), nameof(UpgradeManager.GetLevel))]
    internal static class OrderNoPassiveSkills
    {
        private static void Postfix(UpgradeId id, ref int __result) { if (PassiveLock.Active && PassiveLock.Suppresses(id)) __result = 0; }
    }

    // 게임은 감자를 손에 붙이는 순간(AttachPotato) 깎기 설정(칼날 폭·자동 회전 등)을 정한다.
    // 그래서 붙이기 직전에 채소주문 물건이면 잠그고, 일반 감자면 풀어 둔다. 상자의 첫 채소부터 패시브 없이 깎인다.
    [HarmonyPatch(typeof(PeelSession), nameof(PeelSession.AttachPotato))]
    internal static class OrderLockOnAttach
    {
        private static void Prefix(PeelSession __instance, PotatoInstance potato)
        {
            var crates = DonationCrates.Instance;
            if (crates == null) return;
            try
            {
                if (DonationCrates.IsOrderItem(potato)) crates.EngageOrderLock(__instance);
                else crates.ReleaseOrderLock();
            }
            catch (System.Exception e) { MelonLoader.MelonLogger.Warning($"[PotatoDonation] 채소주문 잠금 처리 실패: {e.Message}"); }
        }
    }
}
