using System;
using System.Collections.Generic;
using System.Text.Json;
using Il2CppPotatoPeeler;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace PotatoDonation
{
    // 후원 채소 상자.
    // 게임 자체의 채소 상자 이벤트(VegetableCrateEvent)와 따로, 게임 상자 자리 옆의 빈 곳(자동 지정)에 상자를 직접 놓는다.
    // - 게임 상자와 줄을 같이 서지 않는다. 후원 상자는 한 번에 하나씩 나오고 나머지는 대기한다.
    // - 채소를 깎아 상자에 다시 넣는 것은 게임 기능 그대로다 (Vegetable.Home → VegetableCrate.Deliver).
    // - 상자를 보내면(게임의 보내기 동작) 최소 개수를 채웠는지로 성공/실패를 정한다.
    // - 제한시간이 지나거나 최소 개수를 못 채우고 보내면 실패: 상자가 사라지고 감자가 늘어난다. 게임 보상·벌금은 없다.
    public class DonationCrates
    {
        private class CrateOrder { public VegetableCrate Prefab; public float Seconds; public FailRange Fail; }

        // 실패 시 쏟아지는 감자 수 (마당 문 해금 전 / 후에 따라 다름). 실패하는 순간의 문 상태(PotatoPileActivator.PileOpen)로 정한다.
        // params: failIndoorMin~failIndoorMax (문 해금 전, 기본 10~50), failOutdoorMin~failOutdoorMax (문 해금 후, 기본 500~1000)
        private struct FailRange { public int InMin, InMax, OutMin, OutMax; }
        private static FailRange ReadFail(JsonElement p)
        {
            int a = Math.Max(0, (int)P(p, "failIndoorMin", 10)), b = Math.Max(0, (int)P(p, "failIndoorMax", 50));
            int c = Math.Max(0, (int)P(p, "failOutdoorMin", 500)), d = Math.Max(0, (int)P(p, "failOutdoorMax", 1000));
            return new FailRange { InMin = Math.Min(a, b), InMax = Math.Max(a, b), OutMin = Math.Min(c, d), OutMax = Math.Max(c, d) };
        }
        private static int SpillFail(FailRange f)
        {
            bool open = Object.FindFirstObjectByType<PotatoPileActivator>()?.PileOpen ?? false;
            int n = open ? Random.Range(f.OutMin, f.OutMax + 1) : Random.Range(f.InMin, f.InMax + 1);
            return n <= 0 ? 0 : Effects.ChangePileBy(+1, n);
        }

        private readonly Queue<CrateOrder> _queue = new Queue<CrateOrder>();
        private CrateOrder _current;
        private VegetableCrate _crate;
        private float _deadline;
        private bool _warned60, _warned10;
        private bool _typesLogged;
        private GUIStyle _style;

        private readonly MelonLoader.MelonLogger.Instance _log;
        private readonly Action<string, bool> _notice;
        private readonly Config _config;

        public static DonationCrates Instance { get; private set; }

        public DonationCrates(MelonLoader.MelonLogger.Instance log, Action<string, bool> notice, Config config)
        {
            Instance = this;
            _log = log; _notice = notice; _config = config;
        }

        private static double P(JsonElement p, string name, double fallback) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : fallback;
        private static string S(JsonElement p, string name) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        // ── 주문 ────────────────────────────────────────────────────────
        // params: seconds(제한시간), failIndoorMin/Max·failOutdoorMin/Max(실패 시 감자 수), crate("CucumberCrate" / "CarrotCrate", 없으면 무작위)
        public string Order(JsonElement p)
        {
            var prefabs = VegetableCrateEvent.Instance?.cratePrefabs;
            if (prefabs == null || prefabs.Length == 0) throw new InvalidOperationException("채소 상자 종류를 찾지 못했습니다 (VegetableCrateEvent 없음).");
            // 히든: hiddenChance 확률로 채소 상자 대신 대왕감자 (이미 대왕감자가 진행 중이면 건너뜀)
            double hidden = Math.Clamp(P(p, "hiddenChance", _config.BossPotatoChance), 0.0, 1.0);
            if (!_giantActive && hidden > 0.0 && Random.value < hidden)
            {
                string bossMsg = TrySpawnGiant(p);
                if (bossMsg != null) return bossMsg;
            }

            string want = S(p, "crate");
            VegetableCrate prefab = null;
            if (!string.IsNullOrEmpty(want))
                foreach (var c in prefabs) if (c != null && c.name.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0) { prefab = c; break; }
            prefab ??= prefabs[Random.Range(0, prefabs.Length)];

            var order = new CrateOrder { Prefab = prefab, Seconds = (float)P(p, "seconds", 300), Fail = ReadFail(p) };
            int ahead = _queue.Count + (_current != null ? 1 : 0);
            _queue.Enqueue(order);
            _log.Msg($"후원 채소 주문: {Info(prefab)}");
            return ahead > 0
                ? $"채소 주문 접수: {Task(prefab)}! 앞에 {ahead}개 대기 중"
                : $"채소 주문: {Task(prefab)}! {Clock(order.Seconds)} 안에 {prefab.minDelivered}개 이상 깎아서 보내세요";
        }

        // ── 히든 대왕감자 ───────────────────────────────────────────────
        // 게임에는 대왕감자(PotatoBoss)가 있지만 이 버전에서는 꺼져 있다 (PeelSession.BeginWorldPeel이 항상 false).
        // 그래서 일반 감자를 크게 만들어 자리에 놓고, 플레이어가 평소처럼 상호작용해서 손으로 깎게 한다.
        // 다 깎으면(PotatoInstance.PeelCounted) 상금, 제한시간 안에 못 깎으면 실패: 감자가 늘어난다.
        // params: bossScale(크기 배수), bossReward(상금 루블), failIndoorMin/Max·failOutdoorMin/Max(실패 시 감자 수),
        //         bossSeconds(대왕감자 제한시간, 없으면 채소 상자와 같은 seconds)
        private PotatoInstance _giant;
        // 패치와 다른 효과가 대왕감자인지 알아보는 데 쓴다 (GiantRules.cs, Effects.GoldenHand).
        public static PotatoInstance CurrentGiant { get; private set; }
        public static bool IsGiant(PotatoInstance p) => p != null && CurrentGiant != null && p.Pointer == CurrentGiant.Pointer;
        private bool _giantActive;
        private float _giantSeconds, _giantDeadline, _giantReward, _giantDoneAt = -1f;
        private FailRange _giantFail;

        // 성공하면 알림 문구, 만들지 못하면 null (채소 상자로 대체).
        private string TrySpawnGiant(JsonElement p)
        {
            try
            {
                var act = Object.FindFirstObjectByType<PotatoPileActivator>();
                if (act == null) { _log.Warning("감자 더미(PotatoPileActivator)를 찾지 못해 채소 상자로 대체합니다."); return null; }
                if (!TryGetSpot(out var spot, out _)) return null;

                float mult = Mathf.Clamp((float)P(p, "bossScale", _config.BossPotatoScale), 1f, 10f);
                var data = act.PileRenderer?.Data;
                float baseScale = data != null ? (data.MinScale + data.MaxScale) * 0.5f : 1f;
                var pos = PickGiantSpot(spot, mult);

                // kinematic=true: 자리에 고정. registerActive=false: 게임의 감자 더미 관리(멀리 있는 감자를 더미로 되돌림 등)에서 제외.
                var potato = act.SpawnLoaded(pos + Vector3.up * 0.3f, Quaternion.Euler(0f, Random.Range(0f, 360f), 0f), baseScale * mult, true, false, act.RandomVariant());
                if (potato == null) { _log.Warning("대왕감자 생성에 실패해 채소 상자로 대체합니다 (SpawnLoaded가 null)."); return null; }

                // 바닥에 붙인다: 충돌체의 가장 낮은 곳이 바닥에 닿게 올린다.
                Physics.SyncTransforms();
                var col = potato.Collider;
                if (col != null)
                {
                    float lift = (pos.y + 0.02f) - col.bounds.min.y;
                    potato.transform.position += Vector3.up * lift;
                    if (potato.Body != null) potato.Body.position = potato.transform.position;
                }

                _giant = potato; CurrentGiant = potato; _giantActive = true; _giantDoneAt = -1f;
                _giantSeconds = (float)P(p, "bossSeconds", P(p, "seconds", 300)); // 대왕감자만 따로 정할 수 있다
                _giantDeadline = Time.time + _giantSeconds;
                _giantReward = (float)P(p, "bossReward", 500);
                _giantFail = ReadFail(p);
                _log.Msg($"대왕감자 등장: 크기 x{mult} (실제 스케일 {baseScale * mult:0.00}), 위치 {potato.transform.position}, 상금 {_giantReward}루블, 제한 {_giantSeconds}초");
                return $"대왕감자 등장! {Clock(_giantSeconds)} 안에 깎으세요";
            }
            catch (Exception e)
            {
                _log.Warning($"대왕감자 생성 실패, 채소 상자로 대체합니다: {e.Message}");
                RemoveGiant(_giant);
                _giantActive = false; _giant = null; CurrentGiant = null;
                return null;
            }
        }

        // 대왕감자를 놓을 바닥. 상자 자리가 비어 있으면 그곳, 상자가 이미 있으면 옆의 빈 곳.
        private Vector3 PickGiantSpot(Vector3 around, float mult)
        {
            float r = 0.3f * mult;
            foreach (float dist in new[] { 0f, 2.5f, 3.5f })
                foreach (var dir in new[] { Vector3.right, Vector3.left, Vector3.forward, Vector3.back })
                {
                    var cand = around + dir * dist;
                    if (!Physics.Raycast(cand + Vector3.up * 1.5f, Vector3.down, out RaycastHit hit, 4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                    if (Mathf.Abs(hit.point.y - around.y) > 0.35f) continue;                                     // 같은 바닥
                    if (Physics.CheckSphere(hit.point + Vector3.up * (r + 0.05f), r, ~0, QueryTriggerInteraction.Ignore)) continue; // 비어 있음
                    return hit.point;
                    // (dist == 0이면 dir은 모두 같은 자리이므로 한 번만 의미가 있다)
                }
            return around;
        }

        // 화면 타이머용. 대왕감자가 진행 중일 때만 true.
        public bool GiantTimer(out float left, out float span)
        {
            left = span = 0f;
            if (!_giantActive || _giantDoneAt >= 0f) return false;
            left = Mathf.Max(0f, _giantDeadline - Time.time);
            span = Mathf.Max(_giantSeconds, 0.01f);
            return true;
        }

        private void TickGiant()
        {
            if (!_giantActive) return;
            if (_giant == null || !_giant.gameObject.activeInHierarchy) // 근무 종료·불러오기 등으로 사라짐
            {
                _log.Warning("대왕감자가 사라져서 주문을 취소했습니다.");
                EndOrderPeel();
                _giantActive = false; _giant = null; CurrentGiant = null;
                _notice("대왕감자가 사라졌습니다", true);
                return;
            }
            if (_giantDoneAt < 0f)
            {
                if (_giant.PeelCounted) _giantDoneAt = Time.time;          // 다 깎음
                else if (Time.time >= _giantDeadline) { FinishGiant(false); return; }
                else return;
            }
            // 다 깎았다. 깎기 화면이 끝나면 정리한다 (최대 3초 기다림).
            var session = Object.FindFirstObjectByType<PeelSession>();
            bool stillPeeling = session != null && session.IsActive && session.Current == _giant;
            if (!stillPeeling || Time.time - _giantDoneAt > 3f) FinishGiant(true);
        }

        private void FinishGiant(bool success)
        {
            var g = _giant;
            EndOrderPeel();
            _giantActive = false; _giant = null; CurrentGiant = null;
            try
            {
                var session = Object.FindFirstObjectByType<PeelSession>();
                if (session != null && session.IsActive && session.Current == g) session.ForceEnd();
            }
            catch (Exception e) { _log.Warning($"대왕감자 깎기 종료 실패: {e.Message}"); }
            RemoveGiant(g);

            if (success)
            {
                try
                {
                    EconomyManager.Instance.AddIncome(Rubles(_giantReward), Effects.Player?.Transform.position ?? Vector3.zero, IncomeSource.Other);
                    _notice($"대왕감자 클리어! {_giantReward:0}루블을 받았습니다", false);
                }
                catch (Exception e) { _notice("대왕감자 클리어!", false); _log.Error($"대왕감자 상금 지급 오류: {e.Message}"); }
                return;
            }
            try
            {
                int n = SpillFail(_giantFail);
                _notice($"대왕감자 실패! 감자 {n}개가 쏟아집니다", true);
            }
            catch (Exception e) { _notice("대왕감자 실패!", true); _log.Error($"대왕감자 실패 처리 오류: {e.Message}"); }
        }

        // ── 채소주문 제한: 기본 도구 + 패시브 스킬 끔 ─────────────────────
        // 채소주문 물건(후원 채소 상자의 채소, 대왕감자)을 깎는 동안에만 적용한다. 다른 감자는 그대로다.
        // - 칼: 처음부터 가진 칼(PeelKnifeDefinition.unlockedByDefault)의 첫 단계(강화 전). 바꿀 수 없다 (GiantRules의 TrySelect/ApplySelected 차단).
        // - 패시브 스킬: 자동 회전, 자동 잡기, 근육 깎기, 두 번째 칼, 극점 깎기, 떨림 치료, 칼날 폭, 완료 기준, 스태미나를 레벨 0으로 본다
        //   (PassiveLock + UpgradeManager.GetLevel 패치 후 UpgradeManager.ApplyAll로 다시 적용).
        // 깎기가 끝나면(다른 감자를 잡거나 깎기 화면을 나가면) 원래 스킬과 칼로 되돌린다.
        private bool _orderLocked;
        private PeelToolDefinition _baseTool;
        public static bool OrderPeeling { get; private set; }
        public static VegetableCrate CurrentCrate { get; private set; }

        // 채소주문 물건인지: 대왕감자이거나, 지금 후원 채소 상자에 속한 채소
        public static bool IsOrderItem(PotatoInstance p)
        {
            if (p == null) return false;
            if (IsGiant(p)) return true;
            if (CurrentCrate == null) return false;
            var veg = p.GetComponent<Vegetable>();
            return veg != null && veg.Home != null && veg.Home.Pointer == CurrentCrate.Pointer;
        }

        private static PeelToolDefinition FindStartingTool(PeelSession session)
        {
            var loadout = PeelToolLoadout.Instance;
            var knives = loadout?.knives;
            if (knives != null)
                for (int i = 0; i < knives.Length; i++)
                {
                    var k = knives[i];
                    if (k != null && k.unlockedByDefault && k.tiers != null && k.tiers.Length > 0 && k.tiers[0] != null) return k.tiers[0];
                }
            return session?.defaultTool;
        }

        // 매 프레임 확인 (안전망): 깎기가 끝났으면 되돌리고, 채소주문 물건을 깎는 중이면 게임이 다시 켠 것을 끈다.
        // 실제로 처음 끄는 시점은 감자를 손에 붙이기 직전이다 (GiantRules.OrderLockOnAttach → EngageOrderLock).
        private void TickOrderPeel()
        {
            var session = Object.FindFirstObjectByType<PeelSession>();
            bool peeling = session != null && session.IsActive && IsOrderItem(session.Current);
            if (peeling) EngageOrderLock(session); else ReleaseOrderLock();
        }

        // 기본 도구 고정 + 패시브 스킬 끔. 여러 번 불러도 된다.
        public void EngageOrderLock(PeelSession session)
        {
            if (session == null) return;
            if (!_orderLocked)
            {
                _baseTool ??= FindStartingTool(session);
                _orderLocked = true;
                OrderPeeling = true;
                PassiveLock.Active = true;
                try { Object.FindFirstObjectByType<UpgradeManager>()?.ApplyAll(); }
                catch (Exception e) { _log.Warning($"패시브 스킬 끄기 실패: {e.Message}"); }
                _log.Msg($"채소주문: 기본 도구 '{_baseTool?.DisplayName ?? "(없음)"}'로 고정, 패시브 스킬 끔");
            }
            // 게임이 중간에 다시 켜는 것을 막는다.
            if (_baseTool != null && session.ActiveTool != _baseTool) session.SetTool(_baseTool);
            if (session.SecondKnifeUnlocked) session.SecondKnifeUnlocked = false;
            if (session.AutoRotateUnlocked) session.AutoRotateUnlocked = false;
            if (session.AutoHoldUnlocked) session.AutoHoldUnlocked = false;
            if (session.MusclePeelUnlocked) session.MusclePeelUnlocked = false;
        }

        // 원래 도구와 패시브 스킬로 되돌린다. 잠겨 있지 않으면 아무것도 하지 않는다.
        public void ReleaseOrderLock()
        {
            if (!_orderLocked) return;
            _orderLocked = false;
            OrderPeeling = false;
            PassiveLock.Active = false;
            try
            {
                Object.FindFirstObjectByType<UpgradeManager>()?.ApplyAll(); // 원래 스킬 레벨로 다시 적용
                PeelToolLoadout.Instance?.ApplySelected();                    // 원래 칼
                _log.Msg("채소주문: 원래 도구와 패시브 스킬로 되돌렸습니다");
            }
            catch (Exception e) { _log.Warning($"스킬·칼 되돌리기 실패: {e.Message}"); }
        }
        private void EndOrderPeel() => ReleaseOrderLock();
        private void RemoveGiant(PotatoInstance g)
        {
            if (g == null) return;
            try { g.gameObject.SetActive(false); g.ResetRuntimeState(); } catch (Exception e) { _log.Warning($"대왕감자 정리 실패: {e.Message}"); }
            Object.Destroy(g.gameObject);
        }
        private static long Rubles(double v) => (long)Math.Round(v * Math.Max(1L, (long)Currency.UnitsPerRuble));

        // ── 매 프레임 ───────────────────────────────────────────────────
        public void Tick()
        {
            TickOrderPeel();
            TickGiant();
            LogTypesOnce();
            if (_current == null)
            {
                if (_queue.Count > 0) Spawn(_queue.Dequeue());
                return;
            }
            if (_crate == null) // 근무를 나가거나 다시 불러와서 상자가 사라짐
            {
                _log.Warning("후원 채소 상자가 사라져서 주문을 취소했습니다.");
                _current = null;
                return;
            }
            if (_crate.IsClaimed)
            {
                if (_crate.Passed) Finish(true, $"채소 주문 성공! {_crate.DeliveredCount}개를 보냈습니다");
                else Finish(false, $"채소 주문 실패! {_crate.minDelivered}개를 채우지 못했습니다");
                return;
            }
            float left = _deadline - Time.time;
            if (!_warned60 && left <= 60f && _current.Seconds > 90f) { _warned60 = true; _notice("채소 상자 1분 남았습니다!", true); }
            if (!_warned10 && left <= 10f && _current.Seconds > 20f) { _warned10 = true; _notice("채소 상자 10초 남았습니다!", true); }
            if (left <= 0f) Finish(false, "채소 주문 실패! 시간 초과");
        }

        private void Spawn(CrateOrder o)
        {
            if (!TryGetSpot(out var pos, out var rot)) { _queue.Enqueue(o); return; } // 플레이어가 없으면 다음 프레임에 다시
            var go = Object.Instantiate(o.Prefab.gameObject, pos, rot);
            go.name = "SoopDonationCrate";
            var crate = go.GetComponent<VegetableCrate>();
            // 스토리 편지·선택지는 떼어 낸다 (Start 전에). 후원 상자가 이야기 진행을 건드리지 않게.
            crate.letter = null;
            crate.letterChoice = null;
            crate.aftermathLetter = null;
            _crate = crate; CurrentCrate = crate;
            _current = o;
            _deadline = Time.time + o.Seconds;
            _warned60 = _warned10 = false;
            _notice($"후원 채소 상자 도착! {Clock(o.Seconds)} 안에 깎아서 보내세요", false);
        }

        private void Finish(bool success, string message)
        {
            var o = _current;
            _current = null;
            RemoveCrate();
            if (success) { _notice(message, false); return; }
            try
            {
                int n = SpillFail(o.Fail);
                _notice($"{message} 감자 {n}개가 쏟아집니다", true);
            }
            catch (Exception e)
            {
                _notice(message, true);
                _log.Error($"채소 주문 실패 처리 오류: {e.Message}");
            }
        }

        // 깎던 채소를 내려놓게 하고, 상자와 채소를 모두 없앤다.
        private void RemoveCrate()
        {
            var crate = _crate;
            _crate = null; CurrentCrate = null;
            EndOrderPeel();
            if (crate == null) return;
            try
            {
                var session = Object.FindFirstObjectByType<PeelSession>();
                var cur = session != null && session.IsActive ? session.Current : null;
                var veg = cur != null ? cur.GetComponent<Vegetable>() : null;
                if (veg != null && veg.Home == crate) session.ForceEnd();
            }
            catch (Exception e) { _log.Warning($"깎던 채소 정리 실패: {e.Message}"); }
            var list = crate._vegetables;
            if (list != null)
                for (int i = 0; i < list.Count; i++) { var v = list[i]; if (v != null) Object.Destroy(v.gameObject); }
            Object.Destroy(crate.gameObject);
        }

        // ── 위치 ────────────────────────────────────────────────────────
        // 후원 채소 상자(와 대왕감자)는 후원이 올 때 플레이어 앞 바닥에 놓는다. 상자는 플레이어를 바라본다.
        // 바로 앞이 벽이나 물건으로 막혀 있으면 조금 멀리, 비스듬히 앞, 옆 순서로 빈 바닥을 찾는다. 다 막혀 있으면 바로 앞에 놓는다.
        private static readonly Vector3 CrateHalfExtents = new Vector3(0.65f, 0.4f, 0.5f);

        private bool TryGetSpot(out Vector3 pos, out Quaternion rot)
        {
            var player = Effects.Player;
            if (player == null) { pos = default; rot = default; return false; }
            var t = player.Transform;
            var fwd = t.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            fwd.Normalize();
            var right = Vector3.Cross(Vector3.up, fwd);
            var eye = t.position + Vector3.up * 1.2f;
            float feetY = t.position.y;
            foreach (var (along, side) in new[] { (1.6f, 0f), (2.2f, 0f), (1.6f, 1.0f), (1.6f, -1.0f), (2.6f, 0f), (0.6f, 1.6f), (0.6f, -1.6f) })
            {
                var cand = t.position + fwd * along + right * side;
                if (!Physics.Raycast(cand + Vector3.up * 1.5f, Vector3.down, out RaycastHit hit, 4f, ~0, QueryTriggerInteraction.Ignore)) continue;
                if (Mathf.Abs(hit.point.y - feetY) > 0.6f) continue;                                                       // 같은 바닥 (계단·선반 위 제외)
                if (Physics.Linecast(eye, hit.point + Vector3.up * 0.8f, ~0, QueryTriggerInteraction.Ignore)) continue;   // 벽 너머가 아님
                var face = Quaternion.LookRotation(new Vector3(t.position.x - hit.point.x, 0f, t.position.z - hit.point.z).normalized + fwd * 0.0001f);
                var center = hit.point + Vector3.up * (CrateHalfExtents.y + 0.06f);
                if (Physics.CheckBox(center, CrateHalfExtents, face, ~0, QueryTriggerInteraction.Ignore)) continue;        // 비어 있음
                pos = hit.point; rot = Quaternion.Euler(0f, face.eulerAngles.y, 0f);
                return true;
            }
            pos = GroundInFront(player, out var facePlayer);
            rot = Quaternion.Euler(0f, facePlayer, 0f);
            _log.Msg("플레이어 주변에 빈 바닥이 없어 바로 앞에 놓습니다.");
            return true;
        }

        private static Vector3 GroundInFront(Player player, out float facePlayerYaw)
        {
            var t = player.Transform;
            var fwd = t.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
            fwd.Normalize();
            facePlayerYaw = Quaternion.LookRotation(-fwd).eulerAngles.y;
            var origin = t.position + fwd * 1.6f + Vector3.up * 1.5f;
            if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 6f, ~0, QueryTriggerInteraction.Ignore)) return hit.point;
            return t.position + fwd * 1.6f;
        }

        // ── 화면 타이머 (IMGUI) ─────────────────────────────────────────
        public void OnGUI()
        {
            if (_current == null || _crate == null) return;
            float left = Mathf.Max(0f, _deadline - Time.time);
            float frac = _current.Seconds > 0f ? Mathf.Clamp01(left / _current.Seconds) : 0f;
            _style ??= new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, richText = true };

            float w = 560f, h = 72f, x = (Screen.width - w) / 2f, y = Screen.height * 0.16f;
            var old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.72f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 1f, 1f, 0.15f);
            GUI.DrawTexture(new Rect(x + 12f, y + h - 20f, w - 24f, 10f), Texture2D.whiteTexture);
            GUI.color = left <= 10f ? new Color(0.95f, 0.25f, 0.2f) : left <= 30f ? new Color(1f, 0.65f, 0.15f) : new Color(0.45f, 0.85f, 0.4f);
            GUI.DrawTexture(new Rect(x + 12f, y + h - 20f, (w - 24f) * frac, 10f), Texture2D.whiteTexture);
            GUI.color = Color.white;
            string waiting = _queue.Count > 0 ? $"  (대기 {_queue.Count})" : "";
            GUI.Label(new Rect(x, y + 4f, w, 40f), $"{Task(_current.Prefab)}  {_crate.DeliveredCount}/{_current.Prefab.minDelivered}  <color=#ffd36b>{Clock(left)}</color>{waiting}", _style);
            GUI.color = old;
        }

        // ── 정보 ────────────────────────────────────────────────────────
        public static string Clock(float seconds)
        {
            int s = Math.Max(0, (int)Math.Ceiling(seconds));
            return $"{s / 60}:{s % 60:00}";
        }

        private static string Task(VegetableCrate c)
        {
            try { var t = Loc.Text(c.task); if (!string.IsNullOrWhiteSpace(t)) return t; } catch { }
            return c.name.Contains("Cucumber") ? "오이 한 상자 깎기" : c.name.Contains("Carrot") ? "당근 한 상자 깎기" : c.name;
        }

        private static int Count(VegetableCrate c) { try { return c.GetComponentsInChildren<Vegetable>(true).Length; } catch { return 0; } }

        private static string Info(VegetableCrate c) =>
            $"{Task(c)} [{c.name}]: 채소 {Count(c)}개, 최소 전달 {c.minDelivered}개";

        private void LogTypesOnce()
        {
            if (_typesLogged) return;
            var prefabs = VegetableCrateEvent.Instance?.cratePrefabs;
            if (prefabs == null) return;
            _typesLogged = true;
            try { foreach (var c in prefabs) if (c != null) _log.Msg($"채소 상자 종류 - {Info(c)}"); }
            catch (Exception e) { _log.Warning($"채소 상자 정보 읽기 실패: {e.Message}"); }
        }
    }
}







