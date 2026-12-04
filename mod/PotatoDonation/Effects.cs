using System;
using System.Collections.Generic;
using System.Text.Json;
using HarmonyLib;
using Il2CppPotatoPeeler;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace PotatoDonation
{
    // 후원 효과. Apply()는 메인 스레드에서만 호출한다. 적용할 수 없으면 예외를 던진다(서버에는 REVIEW로 보고).
    // 시간 효과는 같은 효과가 다시 오면 남은 시간을 늘린다.
    public class Effects
    {
        public static bool ForceSnow; // SnowStorm.SetEmission 패치가 읽는다

        private readonly MelonLoader.MelonLogger.Instance _log;
        private readonly Action<string, bool> _notice;
        private readonly Dictionary<string, float> _until = new Dictionary<string, float>();
        private readonly Dictionary<string, JsonElement> _params = new Dictionary<string, JsonElement>();

        // 원래 값 보관 (효과가 끝나면 되돌린다)
        private PlayerMove _speedTarget; private float _baseMove, _baseSprint, _appliedSpeed = 1f;
        private PuppyCompanion _puppy; private float _pMouth, _pWalk, _pTrot, _pDrain, _pFetch;
        private readonly List<(PotatoPeelMachine m, float seconds)> _boostedMachines = new List<(PotatoPeelMachine, float)>();

        private float _slipTimer;
        public DonationCrates Crates; // 후원 채소 상자 (DonationCrates.cs)
        private ConeVision _cone; // 고깔고깔 대작전 (ConeVision.cs)

        public Effects(MelonLoader.MelonLogger.Instance log, Action<string, bool> notice) { _log = log; _notice = notice; }

        public static Player Player => Object.FindFirstObjectByType<Player>();
        public static bool InGame => EconomyManager.Instance != null && PotatoTracker.Instance != null && Object.FindFirstObjectByType<Player>() != null;

        private static long Rubles(double v) => (long)Math.Round(v * Math.Max(1L, (long)Currency.UnitsPerRuble));
        private static double P(JsonElement p, string name, double fallback) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : fallback;
        private bool Active(string key) => _until.TryGetValue(key, out var t) && Time.time < t;

        private void StartTimed(string key, JsonElement p, double defaultSeconds)
        {
            float seconds = (float)P(p, "seconds", defaultSeconds);
            float start = Active(key) ? _until[key] : Time.time;
            _until[key] = start + seconds;
            _span[key] = _until[key] - Time.time; // 타이머 막대의 기준 길이. 연장하면 새 남은 시간으로 막대가 다시 찬다.
            _params[key] = p;
        }
        private readonly Dictionary<string, float> _span = new Dictionary<string, float>();

        // ── 후원 효과 목록 ──────────────────────────────────────────────
        // type  = 서버 보상표(server/config/rules/potato-please.json)의 reward 이름
        // amount = 보상표 계산 결과 개수 (eq 규칙이면 1)
        // p     = 보상표의 params (시간, 배율, 금액 등). 값이 없으면 아래 기본값을 쓴다.
        // 돌려주는 문자열은 게임 화면 알림으로 뜬다. 적용할 수 없으면 예외 → 서버에 REVIEW로 보고된다.
        public string Apply(string type, long amount, JsonElement p)
        {
            switch (type)
            {
                // [시험용] 돈 지급. amount 루블.
                // 게임 API: EconomyManager.AddIncome(금액, 위치, IncomeSource.Other)
                case "cash": EconomyManager.Instance.AddIncome(Rubles(amount), Vector3.zero, IncomeSource.Other); return $"{amount}루블 지급";

                // [별풍선 11개] 상금. params.amount 루블(기본 100)을 플레이어 위치에 지급한다.
                // 게임 API: EconomyManager.AddIncome(금액, 플레이어 위치, IncomeSource.Other)
                case "prize":
                {
                    double a = P(p, "amount", 100) * amount;
                    EconomyManager.Instance.AddIncome(Rubles(a), Player.Transform.position, IncomeSource.Other);
                    return $"상금! {a:0}루블을 받았습니다";
                }

                // [별풍선 7개] 벌금. params.amount 루블(기본 100)을 뗀다. 잔액이 모자라면 빚이 된다.
                // 게임 API: EconomyManager.Fine(금액)
                case "fine":
                {
                    double a = P(p, "amount", 100) * amount;
                    EconomyManager.Instance.Fine(Rubles(a));
                    return $"벌금! {a:0}루블을 냈습니다";
                }


                // [별풍선 14개] 눈보라 이벤트. 게임의 실제 눈보라 이벤트를 발동하고, 눈보라 시야 효과를 함께 건다.
                // - 시야 효과(params.seconds초, 기본 180): 눈이 rateScale배 많이, 옆바람 wind, 낙하 속도 fall, 하얀 안개(fogDensity),
                //   야외에서 얼어붙는 속도 chillFactor배. 화면 오른쪽 위에 "눈보라" 타이머가 뜬다. 다시 터지면 시간이 늘어난다.
                // - SnowStorm 오브젝트가 없는 아주 초반 구간에서는 실패(REVIEW).
                // - 이미 진행 중이면 화염방사기로 녹인 부분만 다시 얼린다. 클리어한 세이브에서도 다시 발동한다.
                // - 발동하면: 마당 감자 얼리기, 전원 차단, 강아지 실내 이동, 도어 잠금, 카메라 흔들기 등 게임 전체 연출.
                // - 화염방사기로 녹여야 다시 작업 가능. params.grantFlamethrower: true면 화염방사기를 먼저 지급(기본 true).
                // 게임 API: UpgradeManager.GrantLevel(UpgradeId.Flamethrower) → PlayerToolSwitcher.Select(Flamethrower),
                //          SnowStorm.BeginOnset() → Strike(false) → StrikeWorld(false)
                case "blizzard": return StartBlizzard(p);

                // 화염방사기 지급. 업그레이드로 사지 않아도 즉시 지급한다.
                // 이미 가지고 있으면 바로 화염방사기로 전환한다.
                // 게임 API: UpgradeManager.GrantLevel(UpgradeId.Flamethrower, 1), PlayerToolSwitcher.Select(PlayerTool.Flamethrower, force:true)
                case "grantFlamethrower": return Effects.GiveFlamethrower();

                // [별풍선 16개] 정전. 메인 전원을 차단하고, 차단기는 수리 미니게임(PowerMinigame.cs)을 params.stages번 성공해야 올라간다.
                // params.seconds > 0이면 그 시간 뒤 자동 복구. 이미 정전 중이면 수리 단계와 시간을 늘린다.
                // 게임 API: PowerGrid.HasMain / MainsOn / TripMains(false) / FindMain() → PowerSwitch.Toggle()
                case "powerOut": return StartPowerOut(p);

                // [별풍선 19개] 고깔고깔 대작전. params.seconds(기본 20)초 동안 화면 가운데 감자 하나 크기의 원만 보이고 나머지는 검게 가린다. 화면은 흑백.
                // params.radius = 원의 반지름(화면 높이 대비, 기본 0.03), params.darkness = 바깥 가림 정도(1 = 완전히 검게). 다시 오면 시간이 늘어난다.
                // 게임 API: uGUI Canvas(ScreenSpaceOverlay) + URP Volume(ColorAdjustments.saturation -100). 자세한 내용은 ConeVision.cs
                case "coneVision": StartTimed("cone", p, 20); return $"고깔고깔 대작전! {P(p, "seconds", 20):0}초 동안 가운데만 보입니다";

                // [별풍선 2개] 채소 주문. 게임 상자와 별도로 후원 채소 상자를 놓고, params.seconds(기본 300)초 안에
                // 최소 개수를 깎아 보내야 한다. 실패하면 상자가 사라지고 감자가 params.failPercent%(기본 10) 늘어난다.
                // 게임 API: VegetableCrateEvent.cratePrefabs(상자 종류) → Object.Instantiate로 직접 생성,
                //          VegetableCrate.IsClaimed/Passed/DeliveredCount로 판정. 자세한 내용은 DonationCrates.cs
                case "vegetableOrder": return Crates.Order(p);

                // [별풍선 3개] 기계 고장. 깎는 기계마다 호퍼에 감자가 있으면 걸림(직접 빼내야 다시 돎),
                // 비어 있으면 그 기계의 전원 스위치를 내린다. 기계가 하나도 없으면 실패(REVIEW).
                // 게임 API: PotatoPeelMachine.AllInScene / Head / TryJam, PowerGrid.FindSwitchFor, PowerSwitch.Toggle, PowerGrid.TripMains
                case "machineBreak": return BreakMachines();

                // [별풍선 4개] 탈진. params.seconds(기본 30)초 동안 이동 속도 × params.factor(기본 0.4).
                // 게임 API: PlayerMove.moveSpeed / sprintSpeed 를 바꿨다가 끝나면 되돌린다 (Tick → ApplySpeed)
                case "exhaust": StartTimed("exhaust", p, 30); return $"탈진! {P(p, "seconds", 30):0}초 동안 느려집니다";

                // [별풍선 9개] 유체화. params.seconds(기본 30)초 동안 이동 속도 × params.factor(기본 1.8). 탈진과 겹치면 곱한다.
                // 게임 API: PlayerMove.moveSpeed / sprintSpeed (Tick → ApplySpeed)
                case "ghost": StartTimed("ghost", p, 30); return $"유체화! {P(p, "seconds", 30):0}초 동안 빨라집니다";

                // 빙글빙글. params.seconds(기본 10)초 동안 제자리에서 못 움직이고, 시야가 초당 params.degreesPerSecond(기본 240)도 돌면서 위아래로 출렁인다 (bobDegrees, bobPerSecond).
                // 게임 API: PlayerLook.AddYaw(각도) 를 매 프레임 호출
                case "carousel": StartTimed("carousel", p, 10); return "빙글빙글!";

                // [별풍선 20개] 만취. params.seconds(기본 30)초 동안 시야가 술 취한 듯 천천히 출렁이고(좌우 params.sway도, 위아래 그 절반),
                // 시야각이 params.fovSwing도만큼 커졌다 작아졌다 한다. 몇 초마다 고개가 휙 꺾인다(딸꾹).
                // 플레이어가 마우스로 보는 방향은 그대로 움직일 수 있다 (흔들림만 더한다).
                // 게임 API: PlayerLook.Yaw / Pitch / SetRotation (Tick → TickDrunk), Camera.main.fieldOfView (LateTick → 끝나면 되돌림)
                case "drunk": StartTimed("drunk", p, 30); return $"만취! {P(p, "seconds", 30):0}초 동안 세상이 출렁출렁합니다";

                // [별풍선 6개] 미끌손. params.seconds(기본 30)초 동안 1초마다 params.chancePerSecond(기본 0.3) 확률로
                // 미끄러진다: 크레인에 타고 있으면 내리고, 화염방사기는 1번(손)으로 바뀌고, 든 물건·감자와 깎던 감자를 놓친다.
                // 게임 API: PhysicsGrabber.IsGrabbing / ForceRelease, PeelSession.IsActive / ForceEnd (Tick → Slip)
                case "slipperyHands": StartTimed("slippery", p, 30); return $"미끌손! {P(p, "seconds", 30):0}초 동안 손에 든 것을 놓칠 수 있습니다";

                // [별풍선 10개] 황금손. params.seconds(기본 30)초 동안 손에 잡은 감자·깎기 시작한 감자가 바로 깎인 상태가 되고
                // 손으로 깎은 감자로 집계된다. 채소·언 감자·이미 깎은 감자는 제외.
                // 게임 API: PotatoInstance.ApplyMachinePeel, PotatoTracker.NotePeeled(PeelSource.Hand), PotatoInstance.MarkPeelCounted (Tick → GoldenHand)
                case "goldenHand": StartTimed("golden", p, 30); return $"황금손! {P(p, "seconds", 30):0}초 동안 손에 든 감자가 깎입니다";

                // [별풍선 8개] 강아지 부스터. params.seconds(기본 60)초 동안 강아지 깎기·이동 속도 × params.factor(기본 3), 지치지 않음.
                // 강아지가 없으면 깎는 기계 속도를 대신 올린다. 둘 다 없으면 실패(REVIEW).
                // 게임 API: PuppyCompanion.mouthPeelSeconds / walkSpeed / trotSpeed / energyDrainPerSecond / fetchEnergyCost,
                //          PotatoPeelMachine._secondsPerPotato (끝나면 원래 값으로 되돌림)
                case "puppyBoost": return StartPuppyBoost(p);

                // [별풍선 12개] 감자 증가. 다 깎은 감자 수의 params.percent%(기본 10, 최소 1개)를 더한다.
                // 더미 위에 붓고, 더미에 못 넣으면 플레이어 앞에 실제 감자로 떨어뜨린다.
                // 게임 API: PotatoPileActivator.RegisterDetached + SpawnGrain (감자 자루·집게 크레인과 같은 방식),
                //          실패 시 PotatoPileActivator.SpawnFromDetached. 감자 수는 PotatoTracker.PeeledCount 기준.
                case "potatoUp": { int n = ChangePile(+1, P(p, "percent", 10)); return $"감자 {n}개가 쏟아집니다!"; }

                // [별풍선 13개] 감자 감소. 다 깎은 감자 수의 params.percent%(기본 10, 최소 1개)를 더미에서 덜어낸다.
                // 게임 API: PotatoPileActivator.CullPile(남길 개수), PotatoPileRenderer.Count
                case "potatoDown": { int n = ChangePile(-1, P(p, "percent", 10)); return $"감자 {n}개가 줄어들었습니다"; }

                // 감자 개수 증가. params.min~max개(무작위, 없으면 count개)를 마당 더미에 붓는다.
                // 마당 문 해금 전에는 붓지 않고 "마당에 쌓인 감자"로 모아 뒀다가, 문이 열리면 한꺼번에 쏟아진다 (YardStack, 파일에 저장).
                // 많을 때(수만 개)는 한 프레임에 몇 ms씩 나눠서 붓는다 (TickPour). 물리 감자로 바꾸지 않는다.
                case "potatoAdd":
                {
                    int n = RangeCount(p, amount);
                    if (!YardOpen) { AddYardStack(n); return $"감자 {n:N0}개가 마당에 쌓입니다! 문이 열리면 쏟아집니다 (쌓인 감자 {YardStack:N0}개)"; }
                    _pour += n;
                    return $"감자 {n:N0}개가 쏟아집니다!";
                }

                // 감자 개수 감소. params.min~max개(무작위, 없으면 count개)를 줄인다.
                // 아직 안 쏟아진 감자(마당에 쌓인 감자, 붓는 중인 감자)부터 줄이고, 남으면 더미에서 덜어낸다.
                case "potatoRemove":
                {
                    int n = RangeCount(p, amount), left = n;
                    int fromStack = Math.Min(left, YardStack); if (fromStack > 0) { AddYardStack(-fromStack); left -= fromStack; }
                    int fromPour = Math.Min(left, _pour); _pour -= fromPour; left -= fromPour;
                    int fromPile = left > 0 ? ChangePileBy(-1, left) : 0;
                    return $"감자 {fromStack + fromPour + fromPile:N0}개가 줄어들었습니다";
                }

                // 나는 토끼. params.seconds(기본 60)초 동안 W와 스페이스바를 계속 누른 것처럼 앞으로 가면서 계속 점프한다.
                // 점프할 때마다 화면 아래 말풍선으로 "깡충!" / "껑충!"이 번갈아 뜬다.
                // 게임 API: PlayerMove._controller(CharacterController).Move, PlayerMove.IsGrounded / QueueJump (Tick → TickRabbit)
                case "rabbit": StartTimed("rabbit", p, 60); return $"나는 토끼! {P(p, "seconds", 60):0}초 동안 깡충깡충 뜁니다";

                // [별풍선 2개] 감자 채팅. params.seconds(기본 60)초 동안 시청자가 채팅에 "감자"를 치면 채팅 1개당 감자를 더한다.
                // 문 해금 전 perChatIndoor개(기본 3), 해금 후 perChatOutdoor개(기본 10). 서버는 채팅 수만 보낸다(perChat 1).
                // 채팅 집계는 연결 창(link.html)과 서버가 하고, 모드는 서버가 보낸 개수만큼 더미에 붓는다 (AddChatPotatoes).
                // 화면 왼쪽에 "추가한 감자 : N개"와 남은 시간을 띄운다. 진행 중에 또 오면 시간이 늘어나고 개수는 이어서 센다.
                case "potatoChat":
                {
                    if (!Active("potatoChat")) _chatAdded = 0;
                    StartTimed("potatoChat", p, 60);
                    return $"감자 채팅! {P(p, "seconds", 60):0}초 동안 채팅에 '감자'를 치면 감자가 늘어납니다";
                }

                // [별풍선 22개] 자석손. params.seconds(기본 20)초 동안 반경 radius(기본 6m) 안의 안 깎은 감자가 플레이어 손앞으로 끌려온다.
                // strength = 끌어당기는 힘(기본 15).
                // 게임 API: PotatoInstance.All, PotatoInstance.Body(Rigidbody) 속도 변경 (Tick → TickPotatoForces)
                case "magnetHand": StartTimed("magnet", p, 20); return $"자석손! {P(p, "seconds", 20):0}초 동안 감자가 손으로 끌려옵니다";

                // 수호천사. params.chance(기본 0.3) 확률로, 지금 걸려 있는 방해 효과 하나를 무작위로 없앤다 (눈보라는 제외).
                // 대상: 탈진, 빙글빙글, 만취, 미끌손, 고깔고깔 대작전, 나는 토끼, 후원 정전.
                case "guardianAngel": return GuardianAngel(p);

                default: throw new InvalidOperationException($"알 수 없는 보상: {type}");
            }
        }
        // ── 매 프레임 ───────────────────────────────────────────────────
        public void Tick()
        {
            float dt = Time.deltaTime;
            var player = Player;

            // 이동 속도: 탈진과 유체화를 곱해서 적용
            float speed = 1f;
            if (Active("exhaust")) speed *= (float)P(_params["exhaust"], "factor", 0.4);
            if (Active("ghost")) speed *= (float)P(_params["ghost"], "factor", 1.8);
            if (Active("carousel")) speed = 0f; // 빙글빙글 중에는 제자리에서 돈다
            if (PowerGame.IsOpen || GrantMenu.IsOpen) speed = 0f; // 정전 수리 미니게임·직접 지급 창(F7) 중에는 움직이지 않는다 (방향키·WASD를 그 창이 쓴다)
            ApplySpeed(player?.Move, speed);

            TickCarousel(player, dt);

            if (Active("slippery"))
            {
                _slipTimer += dt;
                if (_slipTimer >= 1f) { _slipTimer = 0f; if (Random.value < P(_params["slippery"], "chancePerSecond", 0.3)) Slip(); }
            }

            if (Active("golden")) GoldenHand();

            TickPotatoForces(player, dt);

            TickSnow(player);
            TickFlameThaw(player);
            TickPuppy();
            TickPowerOut();
            TickDrunk(player);
            TickRabbit(player);
            TickAngel();
            TickYard();
            _cone ??= new ConeVision(_log);
            bool coneOn = Active("cone");
            _cone.Tick(coneOn, coneOn ? (float)P(_params["cone"], "radius", 0.03) : 0f, coneOn ? (float)P(_params["cone"], "darkness", 1) : 0f);
            Crates?.Tick();
        }

        // ── 효과 타이머 (IMGUI) ──────────────────────────────────────────
        // 시간이 걸린 효과는 모두 화면 오른쪽 위에 한 줄씩 쌓아서 보여 준다.
        // - 효과마다 줄이 하나뿐이다. 같은 효과가 또 오면 줄이 늘지 않고 그 줄의 시간이 늘어난다.
        // - 줄은 아래로 차곡차곡 쌓이므로 서로 겹치지 않는다. 끝난 효과는 줄이 빠지고 아래 줄이 올라온다.
        // - 채소 상자 타이머는 가운데 위(DonationCrates.OnGUI)라서 이 목록과 겹치지 않는다.
        private enum TimerKind { Debuff, Buff, Neutral }
        // 표시 순서도 이 순서다. (key, 이름, 종류)
        private static readonly (string key, string label, TimerKind kind)[] TimerRows =
        {
            ("snow", "눈보라", TimerKind.Debuff),
            ("cone", "고깔고깔 대작전", TimerKind.Debuff),
            ("exhaust", "탈진", TimerKind.Debuff),
            ("carousel", "빙글빙글", TimerKind.Debuff),
            ("drunk", "만취", TimerKind.Debuff),
            ("slippery", "미끌손", TimerKind.Debuff),
            ("power", "정전", TimerKind.Debuff),
            ("ghost", "유체화", TimerKind.Buff),
            ("golden", "황금손", TimerKind.Buff),
            ("magnet", "자석손", TimerKind.Buff),
            ("rabbit", "나는 토끼", TimerKind.Debuff),
            ("puppy", "강아지 부스터", TimerKind.Buff),
            ("giant", "대왕감자", TimerKind.Debuff),
        };
        private GUIStyle _timerName, _timerTime;

        // 남은 시간과 기준 길이를 돌려준다. 효과가 꺼져 있으면 false.
        private bool TryGetTimer(string key, out float left, out float span)
        {
            left = span = 0f;
            if (key == "giant") return Crates != null && Crates.GiantTimer(out left, out span);
            if (key == "power")
            {
                if (_powerRestoreAt <= 0f) return false;
                left = _powerRestoreAt - Time.time;
                span = _powerSpan;
            }
            else
            {
                if (!Active(key)) return false;
                left = _until[key] - Time.time;
                span = _span.TryGetValue(key, out var sp) ? sp : left;
            }
            left = Mathf.Max(0f, left);
            span = Mathf.Max(span, 0.01f);
            return true;
        }

        // ── 감자 채팅 ───────────────────────────────────────────────────
        // 서버가 보낸 "감자" 채팅 수만큼 감자를 붓고 화면 왼쪽 카운터를 올린다.
        // 시간이 끝난 직후 늦게 도착한 채팅도 넣는다 (카운터는 끝나고 5초 동안 남아 있다).
        private int _chatAdded;
        private GUIStyle _chatTitle, _chatTime, _chatCount;
        // n = 서버가 보낸 "감자" 채팅 수. 채팅 1개당 감자 수는 게임 단계에 따라 다르다.
        //   마당 더미가 열리기 전(문 해금 전, PileOpen=false): params.perChatIndoor개(기본 3). 실내 바닥에 물리 감자로 떨어진다.
        //   마당 더미가 열린 뒤(PileOpen=true): params.perChatOutdoor개(기본 10). 마당 더미 위에 쌓인다.
        public void AddChatPotatoes(int n)
        {
            if (n <= 0) return;
            var act = Object.FindFirstObjectByType<PotatoPileActivator>();
            var p = _params.TryGetValue("potatoChat", out var pp) ? pp : default;
            int per = act != null && act.PileOpen ? (int)P(p, "perChatOutdoor", 10) : (int)P(p, "perChatIndoor", 3);
            _chatAdded += ChangePileBy(+1, n * Math.Max(1, per));
        }

        private void DrawPotatoChat()
        {
            float left = _until.TryGetValue("potatoChat", out var until) ? until - Time.time : -999f;
            if (left < -5f) return;
            const float w = 340f, h = 96f, margin = 24f;
            _chatTitle ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _chatTime ??= new GUIStyle(_chatTitle) { alignment = TextAnchor.MiddleRight };
            _chatCount ??= new GUIStyle(GUI.skin.label) { fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            float x = margin, y = Screen.height * 0.30f;
            var old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.72f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            if (left > 0f)
            {
                float span = _span.TryGetValue("potatoChat", out var sp) ? Mathf.Max(sp, 0.01f) : left;
                GUI.color = new Color(1f, 1f, 1f, 0.15f);
                GUI.DrawTexture(new Rect(x + 10f, y + h - 10f, w - 20f, 5f), Texture2D.whiteTexture);
                GUI.color = new Color(0.98f, 0.8f, 0.35f);
                GUI.DrawTexture(new Rect(x + 10f, y + h - 10f, (w - 20f) * Mathf.Clamp01(left / span), 5f), Texture2D.whiteTexture);
            }
            GUI.color = Color.white;
            GUI.Label(new Rect(x + 14f, y + 6f, w - 28f, 28f), left > 0f ? "채팅에 '감자'를 치세요!" : "감자 채팅 끝", _chatTitle);
            GUI.color = left <= 5f && left > 0f ? new Color(1f, 0.35f, 0.3f) : Color.white;
            if (left > 0f) GUI.Label(new Rect(x + 14f, y + 6f, w - 28f, 28f), DonationCrates.Clock(left), _chatTime);
            GUI.color = new Color(0.98f, 0.85f, 0.45f);
            // 숫자가 커져도 한 줄에 들어가도록 쉼표를 넣고, 넘치면 글자를 줄인다 (30 → 최소 16).
            string countText = $"추가한 감자 : {_chatAdded:N0}개";
            var countRect = new Rect(x + 14f, y + 36f, w - 28f, 46f);
            _chatCount.wordWrap = false;
            _chatCount.clipping = TextClipping.Clip;
            int size = 30;
            _chatCount.fontSize = size;
            while (size > 16 && _chatCount.CalcSize(new GUIContent(countText)).x > countRect.width) _chatCount.fontSize = --size;
            GUI.Label(countRect, countText, _chatCount);

            // 서버가 센 "감자" 채팅 수 / 이번 감자 채팅 한도 (후원이 이어지면 한도도 늘어난다). 한도를 채우면 강조한다.
            if (ChatCount >= 0)
            {
                bool full = ChatMax > 0 && ChatCount >= ChatMax;
                string sub = ChatMax > 0 ? (full ? $"채팅 한도 도달 ({ChatCount:N0} / {ChatMax:N0})" : $"감자 채팅 {ChatCount:N0} / 최대 {ChatMax:N0}") : $"감자 채팅 {ChatCount:N0}";
                GUI.color = new Color(0f, 0f, 0f, 0.72f);
                GUI.DrawTexture(new Rect(x, y + h + 4f, w, 30f), Texture2D.whiteTexture);
                GUI.color = full ? new Color(1f, 0.55f, 0.35f) : new Color(0.85f, 0.9f, 0.95f);
                GUI.Label(new Rect(x + 14f, y + h + 5f, w - 28f, 28f), sub, _chatTitle);
            }
            GUI.color = old;
        }
        // 서버 poll 응답의 potatoChatState (Mod.PollLoop가 넣는다). -1 = 정보 없음.
        public static volatile int ChatCount = -1;
        public static volatile int ChatMax;

        // 화면 아래 가운데 말풍선 (만취 "딸꾹!", 나는 토끼 "깡충!"/"껑충!"). 톡 튀어나왔다가 위로 살짝 떠오르며 사라진다.
        private float _hiccupShownAt = -999f, _hiccupOffset, _bubbleLife = 1.2f;
        private string _bubbleText = "딸꾹!";
        private Color _bubbleColor = new Color(0.85f, 0.2f, 0.35f);
        private GUIStyle _hiccupStyle;
        private void ShowBubble(string text, Color color, float life)
        {
            _bubbleText = text; _bubbleColor = color; _bubbleLife = life;
            _hiccupShownAt = Time.time; _hiccupOffset = Random.Range(-60f, 60f);
        }
        private void DrawHiccup()
        {
            float life = _bubbleLife;
            float age = Time.time - _hiccupShownAt;
            if (age < 0f || age > life) return;
            _hiccupStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 34, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false };
            float pop = age < 0.12f ? Mathf.Lerp(0.6f, 1.15f, age / 0.12f) : Mathf.Lerp(1.15f, 1f, Mathf.Clamp01((age - 0.12f) / 0.15f));
            float alpha = age > life - 0.3f ? (life - age) / 0.3f : 1f;
            float w = 150f * pop, h = 64f * pop;
            float cx = Screen.width * 0.5f + _hiccupOffset, by = Screen.height * 0.80f - age * 25f;
            var box = new Rect(cx - w / 2f, by - h, w, h);
            var old = GUI.color; var oldM = GUI.matrix;
            // 말풍선 꼬리 (45도 돌린 작은 사각형)
            GUI.color = new Color(1f, 1f, 1f, 0.95f * alpha);
            GUIUtility.RotateAroundPivot(45f, new Vector2(cx - 18f, by));
            GUI.DrawTexture(new Rect(cx - 18f - 9f * pop, by - 9f * pop, 18f * pop, 18f * pop), Texture2D.whiteTexture);
            GUI.matrix = oldM;
            // 테두리 + 몸통
            GUI.color = new Color(0.15f, 0.1f, 0.05f, 0.9f * alpha);
            GUI.DrawTexture(new Rect(box.x - 3f, box.y - 3f, box.width + 6f, box.height + 6f), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 1f, 1f, 0.95f * alpha);
            GUI.DrawTexture(box, Texture2D.whiteTexture);
            _hiccupStyle.fontSize = Mathf.RoundToInt(34f * pop);
            GUI.color = new Color(_bubbleColor.r, _bubbleColor.g, _bubbleColor.b, alpha);
            GUI.Label(box, _bubbleText, _hiccupStyle);
            GUI.color = old;
        }

        public void OnGUI()
        {
            DrawPotatoChat();
            DrawHiccup();
            DrawYardStack();
            DrawAngelFx();
            PowerGame.OnGUI();
            const float w = 300f, h = 38f, gap = 6f, margin = 24f;
            _timerName ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft };
            _timerTime ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };

            float x = Screen.width - w - margin;
            float y = Screen.height * 0.08f;
            var old = GUI.color;
            foreach (var row in TimerRows)
            {
                if (!TryGetTimer(row.key, out float left, out float span)) continue;
                float frac = Mathf.Clamp01(left / span);

                GUI.color = new Color(0f, 0f, 0f, 0.72f);
                GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
                GUI.color = new Color(1f, 1f, 1f, 0.15f);
                GUI.DrawTexture(new Rect(x + 8f, y + h - 9f, w - 16f, 5f), Texture2D.whiteTexture);
                GUI.color = row.kind == TimerKind.Debuff ? new Color(0.95f, 0.42f, 0.25f)
                          : row.kind == TimerKind.Buff ? new Color(0.45f, 0.85f, 0.4f)
                          : new Color(0.55f, 0.78f, 0.98f);
                GUI.DrawTexture(new Rect(x + 8f, y + h - 9f, (w - 16f) * frac, 5f), Texture2D.whiteTexture);

                GUI.color = Color.white;
                GUI.Label(new Rect(x + 12f, y + 1f, w - 24f, h - 10f), row.label, _timerName);
                GUI.color = left <= 5f ? new Color(1f, 0.35f, 0.3f) : Color.white;
                GUI.Label(new Rect(x + 12f, y + 1f, w - 24f, h - 10f), DonationCrates.Clock(left), _timerTime);

                y += h + gap;
            }
            GUI.color = old;
        }
        // ── 자석손 ──────────────────────────────────────────────────────
        // 플레이어 손앞 반경 안의 안 깎은 감자 속도를 직접 바꿔 끌어온다. 프레임 수와 관계없이 같은 세기가 되도록 dt를 곱한다.
        // 제외: 손에 든 감자, 옮기는 중·고정된 감자, 깎는 중인 감자, 대왕감자, 움직이지 않게 묶인(kinematic) 감자.
        private const float MaxPotatoSpeed = 7f;
        private bool _unparkWarned;
        private void TickPotatoForces(Player player, float dt)
        {
            if (!Active("magnet") || player == null || dt <= 0f) return;
            var all = PotatoInstance.All;
            if (all == null) return;
            var session = Object.FindFirstObjectByType<PeelSession>();
            var peeling = session != null && session.IsActive ? session.Current : null;
            var cam = player.Camera != null ? player.Camera.transform : player.Transform;
            Vector3 hand = cam.position + cam.forward * 1.2f;
            float magRadius = (float)P(_params["magnet"], "radius", 6);
            float magForce = (float)P(_params["magnet"], "strength", 15);

            for (int i = 0; i < all.Count; i++)
            {
                var pot = all[i];
                if (pot == null || !pot.isActiveAndEnabled) continue;
                if (pot.IsHeld || pot.IsCarried || pot.IsPinned || pot.IsJamFrozen) continue;
                if (!IsRawPotato(pot) || (peeling != null && pot.Pointer == peeling.Pointer)) continue;
                // 바닥에 가만히 있는 감자는 게임이 잠재워(Park) 물리를 멈춰 둔다. 범위 안에 들어온 감자만 깨운다.
                if ((hand - pot.transform.position).magnitude >= magRadius) continue;
                if (pot.IsParked)
                {
                    try { pot.Unpark(); } catch (Exception e) { if (!_unparkWarned) { _unparkWarned = true; _log.Warning($"감자 깨우기 실패: {e.Message}"); } continue; }
                }
                var body = pot.Body;
                if (body == null || body.isKinematic) continue;
                Vector3 to = hand - body.position;
                float d = to.magnitude;
                Vector3 v = body.linearVelocity;
                if (d > 0.35f) v += to / d * magForce * dt + Vector3.up * (-Physics.gravity.y) * 0.8f * dt; // 중력을 거의 상쇄해서 띄워 온다
                else v *= Mathf.Clamp01(1f - 8f * dt); // 손앞에 오면 멈춰서 둥둥 뜬다
                if (v.magnitude > MaxPotatoSpeed) v = v.normalized * MaxPotatoSpeed;
                body.WakeUp();
                body.linearVelocity = v;
            }
        }

        // ── 이동 속도 ───────────────────────────────────────────────────
        private void ApplySpeed(PlayerMove move, float factor)
        {
            if (move == null) { _speedTarget = null; _appliedSpeed = 1f; return; }
            if (Math.Abs(factor - _appliedSpeed) < 0.0001f && _speedTarget == move) return;
            if (_speedTarget != move || _appliedSpeed == 1f) { _speedTarget = move; _baseMove = move.moveSpeed; _baseSprint = move.sprintSpeed; }
            move.moveSpeed = _baseMove * factor;
            move.sprintSpeed = _baseSprint * factor;
            _appliedSpeed = factor;
        }

        // ── 만취 ────────────────────────────────────────────────────────
        // 흔들림은 "지난 프레임 대비 변화량"만 더한다. 그래서 플레이어의 마우스 조작은 그대로 먹고, 끝나면 남은 흔들림을 빼서 원래 방향으로 돌아온다.
        private float _drunkYaw, _drunkPitch, _drunkT, _hiccupAt, _hiccupYaw, _hiccupPitch;
        private bool _drunkOn;
        private Camera _drunkCam; private float _baseFov, _appliedFov;

        private void TickDrunk(Player player)
        {
            var look = player?.Look;
            bool on = Active("drunk") && look != null;
            float yaw = 0f, pitch = 0f;
            if (on)
            {
                var p = _params["drunk"];
                float sway = Mathf.Clamp((float)P(p, "sway", 9), 0f, 45f);
                if (!_drunkOn) { _drunkOn = true; _drunkT = 0f; _hiccupAt = Time.time + Random.Range(3f, 6f); _hiccupYaw = _hiccupPitch = 0f; }
                _drunkT += Time.deltaTime;
                float t = _drunkT;
                float ramp = Mathf.Clamp01(t / 2f); // 처음 2초 동안 서서히 취한다
                yaw = ramp * sway * (Mathf.Sin(t * 0.9f) + 0.45f * Mathf.Sin(t * 2.3f + 1.3f));
                pitch = ramp * sway * 0.5f * (Mathf.Sin(t * 0.7f + 0.6f) + 0.4f * Mathf.Sin(t * 1.9f));
                // 딸꾹: 고개가 휙 꺾였다가 1초쯤에 걸쳐 돌아온다.
                if (Time.time >= _hiccupAt)
                {
                    _hiccupAt = Time.time + Random.Range(3f, 6f);
                    _hiccupYaw = Random.Range(-1f, 1f) * sway * 1.5f;
                    _hiccupPitch = Random.Range(0.5f, 1f) * sway * 0.8f;
                    ShowBubble("딸꾹!", new Color(0.85f, 0.2f, 0.35f), 1.2f); // 화면 아래 말풍선 (DrawHiccup)
                }
                float decay = Mathf.Exp(-Time.deltaTime * 3f);
                _hiccupYaw *= decay; _hiccupPitch *= decay;
                yaw += _hiccupYaw; pitch += _hiccupPitch;
            }
            else if (!_drunkOn) return;

            if (look != null)
            {
                float newPitch = look.Pitch + (pitch - _drunkPitch);
                look.SetRotation(look.Yaw + (yaw - _drunkYaw), newPitch);
            }
            _drunkYaw = yaw; _drunkPitch = pitch;
            if (!on) _drunkOn = false; // 마지막 프레임에 남은 흔들림을 뺐다
        }

        // 시야각은 게임이 매 프레임 바꿀 수도 있어서(달리기 등) LateUpdate에서, 게임이 정한 값 위에 출렁임을 더한다.
        public void LateTick()
        {
            bool on = Active("drunk");
            var cam = on ? Camera.main : _drunkCam;
            if (cam == null) { _drunkCam = null; return; }
            if (on)
            {
                // 게임이 이번 프레임에 시야각을 바꿨으면 그것을 새 기준으로 삼는다.
                if (_drunkCam != cam || Mathf.Abs(cam.fieldOfView - _appliedFov) > 0.01f) { _drunkCam = cam; _baseFov = cam.fieldOfView; }
                float swing = Mathf.Clamp((float)P(_params["drunk"], "fovSwing", 10), 0f, 40f) * Mathf.Clamp01(_drunkT / 2f);
                _appliedFov = Mathf.Clamp(_baseFov + swing * Mathf.Sin(_drunkT * 1.3f), 20f, 140f);
                cam.fieldOfView = _appliedFov;
            }
            else
            {
                if (Mathf.Abs(cam.fieldOfView - _appliedFov) < 0.01f) cam.fieldOfView = _baseFov;
                _drunkCam = null;
            }
        }

        // ── 미끌손 ──────────────────────────────────────────────────────
        // 한 번 미끄러지면 지금 상태에 맞는 것을 모두 놓친다.
        // - 집게 크레인에 타고 있으면 내린다 (게임의 정상 하차 경로: ClawCrane.Operated.RequestDismount). 탄 동안에는 이것만 한다.
        // - 화염방사기를 들고 있으면 1번(손)으로 바꾼다 (PlayerToolSwitcher.Select(PlayerTool.Hand)).
        // - 손에 물건·감자를 들고 있으면 떨어뜨린다 (PhysicsGrabber.ForceRelease, 끌어당겨 든 감자는 PotatoPuller.ReleaseAll).
        // - 감자를 깎는 중이면 놓친다 (PeelSession.ForceEnd).
        private void Slip()
        {
            var crane = ClawCrane.Operated;
            if (crane != null && crane.IsOccupied)
            {
                crane.RequestDismount();
                _notice("미끌! 크레인에서 미끄러져 내렸습니다", true);
                return;
            }

            var lost = new List<string>();
            var sw = Object.FindFirstObjectByType<PlayerToolSwitcher>();
            if (sw != null && sw.Current == PlayerTool.Flamethrower)
            {
                sw.Select(PlayerTool.Hand, true);
                lost.Add("화염방사기");
            }
            // 손으로 든 물건: 잡고 있거나(IsGrabbing) 잡는 중(IsEngaged)이면 놓는다. 잡기 장치가 여럿일 수 있어 모두 본다.
            foreach (var grabber in Object.FindObjectsByType<PhysicsGrabber>(FindObjectsSortMode.None))
            {
                if (grabber == null || !(grabber.IsGrabbing || grabber.IsEngaged)) continue;
                bool potato = grabber.Grabbed != null && grabber.Grabbed.GetComponent<PotatoInstance>() != null;
                grabber.ForceRelease();
                lost.Add(potato ? "들고 있던 감자" : "들고 있던 물건");
            }
            // 손앞에 끌어당겨 둥둥 들고 있는 감자들 (PotatoPuller.Captures): 전부 놓는다 (PotatoPuller.ReleaseAll).
            foreach (var puller in Object.FindObjectsByType<PotatoPuller>(FindObjectsSortMode.None))
            {
                int held = puller?.Captures?.Count ?? 0;
                if (held <= 0) continue;
                puller.ReleaseAll();
                lost.Add(held > 1 ? $"들고 있던 감자 {held}개" : "들고 있던 감자");
            }
            // 깎으려고 손에 든 감자: 깎기 시작 전(IsActive가 아직 false)이어도 감자를 들고 있으면 놓친다.
            var session = Object.FindFirstObjectByType<PeelSession>();
            if (session != null && session.Current != null)
            {
                session.ForceEnd();
                lost.Add(session.IsActive ? "깎던 감자" : "들고 있던 감자");
            }
            if (lost.Count == 0)
                _log.Msg($"미끌손: 놓칠 것이 없음 (도구 {sw?.Current}, 잡기 {string.Join(",", System.Linq.Enumerable.Select(Object.FindObjectsByType<PhysicsGrabber>(FindObjectsSortMode.None), x => $"{x.IsGrabbing}/{x.IsEngaged}"))}, 깎기 {session?.IsActive}/{session?.Current != null})");
            if (lost.Count > 0) _notice($"미끌! {string.Join(", ", lost)}를 놓쳤습니다", true);
        }

        // ── 황금손 ──────────────────────────────────────────────────────
        private void GoldenHand()
        {
            var grabber = Object.FindFirstObjectByType<PhysicsGrabber>();
            if (grabber != null && grabber.IsGrabbing && grabber.Grabbed != null)
                GoldPeel(grabber.Grabbed.GetComponent<PotatoInstance>());
            var session = Object.FindFirstObjectByType<PeelSession>();
            if (session != null && session.IsActive)
            {
                var current = session.Current;
                if (IsRawPotato(current)) { session.ForceEnd(); GoldPeel(current); }
            }
        }

        private static bool IsRawPotato(PotatoInstance p) =>
            p != null && !p.IsFactoryPeeled && !p.PeelCounted && !p.IsFrozen && p.GetComponent<Vegetable>() == null && !DonationCrates.IsGiant(p); // 대왕감자는 황금손 제외

        private static void GoldPeel(PotatoInstance p)
        {
            if (!IsRawPotato(p)) return;
            p.ApplyMachinePeel(1.05f);
            PotatoTracker.Instance?.NotePeeled(p, PeelSource.Hand);
            p.MarkPeelCounted();
        }

        // ── 눈 ──────────────────────────────────────────────────────────
        // 눈 = 눈보라 연출 + 추위 가속. 게임의 실제 눈보라 이벤트(정전, 도어 잠금 등)는 일으키지 않는다.
        // params: seconds(기본 120), rateScale(눈 양 배수, 6),
        //         wind(옆바람 세기, 9), fall(추가 낙하 속도, 4), fogDensity(안개 농도, 0.04), chillFactor(추위 배수, 3)
        // 눈 파티클: 눈 오브젝트(SnowStorm.snowfall) 아래의 파티클 전체를 바꾼다.
        // 실제로 보이는 눈송이가 자식 파티클일 수 있고, 게임(FollowingSnowfall.Configure)이 최대 개수(maxParticles)를
        // 처음에 고정해 두기 때문에 생성 속도만 올리면 눈 양이 늘지 않는다. 그래서 최대 개수도 같이 올린다.
        private class SnowPs
        {
            public ParticleSystem Ps;
            public ParticleSystem.MinMaxCurve Rate, Vx, Vy, Vz;
            public bool VelOn; public ParticleSystemSimulationSpace VelSpace;
            public int MaxParticles;
        }
        private readonly List<SnowPs> _snowPss = new List<SnowPs>();
        private bool _snowCaptured, _snowDiagLogged;
        private bool _fogOn; private Color _fogCol; private float _fogDen, _fogStart, _fogEnd; private FogMode _fogMode;
        private BodyTemperature _chillTarget; private float _baseOutsideFreeze;

        private void StartSnow(JsonElement p)
        {
            var storm = SnowStorm.Instance;
            if (storm == null || storm.snowfall == null) throw new InvalidOperationException("눈 효과(SnowStorm)를 찾지 못했습니다.");
            StartTimed("snow", p, 180);
            ForceSnow = true;
            storm.SetEmission(true);
            CaptureSnowLook(storm);
        }

        private static float ConstOf(ParticleSystem.MinMaxCurve c)
        {
            // 상수 모드가 아니면 constant가 0일 수 있다. 큰 쪽 값을 쓴다.
            float v = Math.Max(c.constant, Math.Max(c.constantMax, c.constantMin));
            return v;
        }

        // 원래 값을 처음 한 번만 저장한다 (효과가 연장돼도 다시 저장하지 않는다).
        private void CaptureSnowLook(SnowStorm storm)
        {
            if (_snowCaptured) return;
            _snowPss.Clear();
            foreach (var ps in storm.snowfall.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (ps == null) continue;
                var em = ps.emission; var main = ps.main; var v = ps.velocityOverLifetime;
                _snowPss.Add(new SnowPs { Ps = ps, Rate = em.rateOverTime, VelOn = v.enabled, VelSpace = v.space, Vx = v.x, Vy = v.y, Vz = v.z, MaxParticles = main.maxParticles });
            }
            _fogOn = RenderSettings.fog; _fogCol = RenderSettings.fogColor; _fogDen = RenderSettings.fogDensity;
            _fogStart = RenderSettings.fogStartDistance; _fogEnd = RenderSettings.fogEndDistance; _fogMode = RenderSettings.fogMode;
            _snowCaptured = true;
        }

        private void ApplySnowLook(SnowStorm storm, JsonElement p)
        {
            if (_snowPss.Count == 0) return;
            float rateScale = Math.Max(1f, (float)P(p, "rateScale", 6));
            float fall = (float)P(p, "fall", 4);
            // 옆바람: 세기가 천천히 오르내려서 돌풍처럼 보인다.
            float gust = (float)P(p, "wind", 9) * (0.65f + 0.35f * Mathf.Sin(Time.time * 0.8f));
            foreach (var s in _snowPss)
            {
                if (s.Ps == null) continue;
                var em = s.Ps.emission; var main = s.Ps.main; var v = s.Ps.velocityOverLifetime;
                em.rateOverTime = new ParticleSystem.MinMaxCurve(Math.Max(ConstOf(s.Rate), 1f) * rateScale);
                main.maxParticles = (int)Math.Min(60000, Math.Max(s.MaxParticles, 100) * rateScale);
                v.enabled = true; v.space = ParticleSystemSimulationSpace.World;
                v.x = new ParticleSystem.MinMaxCurve(gust); v.y = new ParticleSystem.MinMaxCurve(-fall); v.z = new ParticleSystem.MinMaxCurve(gust * 0.3f);
            }
            if (!_snowDiagLogged)
            {
                _snowDiagLogged = true;
                foreach (var s in _snowPss)
                {
                    if (s.Ps == null) continue;
                    var em = s.Ps.emission; var main = s.Ps.main; var v = s.Ps.velocityOverLifetime;
                    _log.Msg($"[눈 진단] {s.Ps.gameObject.name}: 재생={s.Ps.isPlaying}, 생성 켜짐={em.enabled}, 생성속도 {ConstOf(s.Rate):0.#}→{ConstOf(em.rateOverTime):0.#}, 최대 {s.MaxParticles}→{main.maxParticles}, 현재 {s.Ps.particleCount}개, 속도 켜짐={v.enabled} y={ConstOf(v.y):0.#} x={v.x.constant:0.#}");
                }
            }

            // 안개와 하얗게 흐려지는 시야
            RenderSettings.fog = true;
            RenderSettings.fogColor = Color.Lerp(_fogCol, new Color(0.82f, 0.87f, 0.93f), 0.85f);
            if (_fogMode == FogMode.Linear)
            {
                RenderSettings.fogStartDistance = 0f;
                RenderSettings.fogEndDistance = Mathf.Max(12f, Mathf.Min(_fogEnd, 45f));
            }
            else RenderSettings.fogDensity = Mathf.Max(_fogDen, (float)P(p, "fogDensity", 0.04));
        }

        private bool _lookDuringStorm;
        private void RestoreSnowLook(bool restoreFog = true)
        {
            if (!_snowCaptured) return;
            _snowCaptured = false; _snowDiagLogged = false;
            foreach (var s in _snowPss)
            {
                if (s.Ps == null) continue;
                var em = s.Ps.emission; var main = s.Ps.main; var v = s.Ps.velocityOverLifetime;
                em.rateOverTime = s.Rate; main.maxParticles = s.MaxParticles;
                v.x = s.Vx; v.y = s.Vy; v.z = s.Vz; v.space = s.VelSpace; v.enabled = s.VelOn;
            }
            _snowPss.Clear();
            if (!restoreFog) return;
            RenderSettings.fog = _fogOn; RenderSettings.fogColor = _fogCol; RenderSettings.fogDensity = _fogDen;
            RenderSettings.fogStartDistance = _fogStart; RenderSettings.fogEndDistance = _fogEnd; RenderSettings.fogMode = _fogMode;
        }
        // 눈이 오는 동안 야외에서 얼어붙는 시간이 chillFactor배 빨라진다 (BodyTemperature.outsideSecondsToFreeze ÷ chillFactor).
        private void TickChill(bool on)
        {
            var bt = on ? BodyTemperature.Instance : _chillTarget;
            if (on && bt != null)
            {
                float factor = Math.Max(1f, (float)P(_params["snow"], "chillFactor", 3));
                if (_chillTarget != bt) { _chillTarget = bt; _baseOutsideFreeze = bt.outsideSecondsToFreeze; }
                bt.outsideSecondsToFreeze = _baseOutsideFreeze / factor;
            }
            else if (!on && _chillTarget != null)
            {
                if (bt != null) bt.outsideSecondsToFreeze = _baseOutsideFreeze;
                _chillTarget = null;
            }
        }

        // ── 화염방사기로 언 감자 녹이기 (보완) ────────────────────────────
        // 게임 화염방사기는 불길이 눈 바닥(SnowField)에 맞았을 때만 그 자리를 녹인다 (Flamethrower.Tick → SnowStorm.Thaw).
        // 후원 눈보라로 감자가 얼었는데 그 자리에 눈 바닥이 없으면(마당 모래 위 등) 불을 쏴도 녹지 않는다.
        // 그래서 쏘는 동안 조준선이 맞은 곳이 눈 바닥이 아니면, 게임과 같은 반경·세기·간격으로 그 자리를 녹인다.
        // 눈 바닥에 맞으면 게임이 녹이므로 건드리지 않는다 (두 번 녹이지 않게).
        private float _flameThawTimer;
        private void TickFlameThaw(Player player)
        {
            if (!Flamethrower.AnyFiring || player == null) { _flameThawTimer = 0f; return; }
            var storm = SnowStorm.Instance;
            if (storm == null) return;
            var ft = Object.FindFirstObjectByType<Flamethrower>();
            if (ft == null || !ft.IsFiring) return;
            _flameThawTimer += Time.deltaTime;
            if (_flameThawTimer < Mathf.Max(0.05f, ft.tickInterval)) return;
            _flameThawTimer = 0f;
            var cam = Camera.main;
            if (cam == null) return;
            var ray = new Ray(cam.transform.position, cam.transform.forward);
            var hits = Physics.RaycastAll(ray, Mathf.Max(2f, ft.reach), ~0, QueryTriggerInteraction.Ignore);
            RaycastHit best = default; bool found = false;
            var me = player.Transform;
            foreach (var h in hits)
            {
                if (h.collider == null || h.transform.IsChildOf(me) || h.transform.IsChildOf(ft.transform)) continue; // 내 몸과 화염방사기는 제외
                if (!found || h.distance < best.distance) { best = h; found = true; }
            }
            if (!found) return;
            if (best.collider.GetComponentInParent<SnowField>() != null) return; // 눈 바닥: 게임이 녹인다
            try { storm.Thaw(best.point, Mathf.Max(0.5f, ft.thawRadius), ft.thawRate); }
            catch (Exception e) { if (!_flameThawWarned) { _flameThawWarned = true; _log.Warning($"화염방사기 녹이기 보완 실패: {e.Message}"); } }
        }
        private bool _flameThawWarned;

        private void TickSnow(Player player)
        {
            var storm = SnowStorm.Instance;
            bool on = Active("snow");
            if (on && storm != null && storm.snowfall != null && player != null)
            {
                var t = player.Transform;
                storm.snowfall.transform.position = t.position + t.forward * storm.snowfallOffset.z + Vector3.up * storm.snowfallOffset.y;
            }
            // 게임 눈보라가 진행 중에 시야 효과를 걸었는데 플레이어가 다 녹여서 게임 눈보라가 끝났으면, 시야 효과도 같이 끝낸다.
            // 이때 안개는 게임이 이미 원래대로 되돌렸으므로(SnowStorm.RestoreRenderSettings) 우리가 다시 덮어쓰지 않는다.
            bool stormEnded = on && _lookDuringStorm && storm != null && !storm.StormActive;
            if (stormEnded) { _until.Remove("snow"); on = false; }
            if (on && storm != null) { CaptureSnowLook(storm); ApplySnowLook(storm, _params["snow"]); }
            TickChill(on);
            if (!on && ForceSnow)
            {
                ForceSnow = false;
                RestoreSnowLook(restoreFog: !stormEnded);
                _lookDuringStorm = false;
                if (storm != null && !storm.StormActive) storm.SetEmission(false);
            }
        }
        // ── 눈보라 이벤트 ────────────────────────────────────────────────
        private string StartBlizzard(JsonElement p)
        {
            var storm = SnowStorm.Instance;
            if (storm == null) throw new InvalidOperationException("SnowStorm 오브젝트를 찾지 못했습니다. 아주 초반 구간일 수 있습니다.");

            // params.grantFlamethrower(기본 true): 화염방사기를 먼저 지급한다.
            bool give = !(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("grantFlamethrower", out var gfv) && gfv.ValueKind == JsonValueKind.False);
            string flameMsg = "";
            if (give)
            {
                try { Effects.GiveFlamethrower(); flameMsg = " 화염방사기를 지급했습니다."; }
                catch (Exception e) { _log.Warning($"화염방사기 지급 실패(눈보라 계속 진행): {e.Message}"); }
            }

            // 이미 진행 중이면 화염방사기로 녹인 부분만 다시 얼린다.
            if (storm.StormActive)
            {
                try { storm.FreezeYard(); storm.SetEmission(true); }
                catch (Exception e) { _log.Warning($"눈 재적설 실패: {e.Message}"); }
                StartBlizzardLook(storm, p);
                return $"눈보라 재적설!{flameMsg} 녹인 부분이 다시 얼었습니다";
            }

            // 발동 전이거나 이미 클리어된 세이브 모두 StrikeWorld로 직접 연출한다.
            try
            {
                var field = storm.snowField;
                if (field != null && !field.isActiveAndEnabled)
                {
                    field.gameObject.SetActive(true);
                    try { field.Build(); } catch (Exception e2) { _log.Warning($"SnowField.Build 실패: {e2.Message}"); }
                }
                storm._Struck_k__BackingField = false;
                storm.StrikeWorld(false);
            }
            catch (Exception e)
            {
                _log.Warning($"StrikeWorld 실패, BeginOnset으로 대체: {e.Message}");
                try { storm.BeginOnset(); } catch (Exception e2) { _log.Warning($"BeginOnset도 실패: {e2.Message}"); }
            }
            // 게임 눈보라 연출(안개 등)이 먼저 걸린 뒤에 시야 효과를 건다. 그래야 끝날 때 게임 눈보라 상태로 되돌아간다.
            StartBlizzardLook(storm, p);
            return $"눈보라 발동!{flameMsg} 시야가 흐려집니다. 화염방사기로 감자를 녹이세요";
        }

        // 눈보라 시야 효과 (눈 양·바람·낙하 속도·안개·추위). 내부 키는 "snow"를 쓴다.
        private void StartBlizzardLook(SnowStorm storm, JsonElement p)
        {
            try { StartSnow(p); _lookDuringStorm = storm.StormActive; }
            catch (Exception e) { _log.Warning($"눈보라 시야 효과 실패: {e.Message}"); }
        }

        // ── 화염방사기 지급 ───────────────────────────────────────────────
        // ForceFlamethrowerUnlocked = true 이면 IsToolUnlocked(Flamethrower) 패치가 항상 true를 반환한다.
        // 이렇게 해야 단말기 "해제하세요" HUD가 사라지고, Select()도 정상 경로로 호출된다.
        public static bool ForceFlamethrowerUnlocked;

        public static string GiveFlamethrower()
        {
            var shop = Object.FindFirstObjectByType<UpgradeManager>();
            if (shop == null) throw new InvalidOperationException("UpgradeManager를 찾지 못했습니다.");
            bool hadIt = PlayerToolSwitcher.FlamethrowerOwned;
            // GrantLevel로 실제 업그레이드 레벨을 올려 저장에 반영한다.
            if (!hadIt) { shop.GrantLevel(UpgradeId.Flamethrower, 1); }
            // 패치 플래그를 세워 HUD와 Select의 IsUnlocked 체크가 통과하게 한다.
            ForceFlamethrowerUnlocked = true;
            var sw = Object.FindFirstObjectByType<PlayerToolSwitcher>();
            if (sw == null) throw new InvalidOperationException("PlayerToolSwitcher를 찾지 못했습니다.");
            sw.Select(PlayerTool.Flamethrower, false); // force=false: 정상 경로로 선택 (IsUnlocked가 패치돼 있으므로 통과)
            return hadIt ? "화염방사기로 전환했습니다" : "화염방사기를 지급했습니다";
        }

        public static void RevokeFlamethrower()
        {
            ForceFlamethrowerUnlocked = false;
            var shop = Object.FindFirstObjectByType<UpgradeManager>();
            // 실제 업그레이드 레벨은 건드리지 않는다 (저장된 세이브 보호).
            // HUD는 패치 플래그 해제만으로 "잠금" 표시로 돌아간다.
            var sw = Object.FindFirstObjectByType<PlayerToolSwitcher>();
            if (sw != null && sw.Current == PlayerTool.Flamethrower)
                sw.Select(PlayerTool.Hand, true);
        }


        // ── 정전 ────────────────────────────────────────────────────────
        private float _powerRestoreAt, _powerSpan;
        public PowerMinigame PowerGame { get; } = new PowerMinigame();

        // 정전: 메인 전원을 내리고 차단기를 잠근다 (PowerMinigame.Locked).
        // 플레이어가 차단기를 올리려 하면 PowerSwitch.Toggle/Set 패치가 막고 수리 미니게임을 연다 (PowerMinigamePatches).
        // 미니게임을 stages번 성공하면 전원이 돌아온다. params.seconds > 0이면 그 시간 뒤 자동 복구도 한다.
        private string StartPowerOut(JsonElement p)
        {
            if (!PowerGrid.HasMain) throw new InvalidOperationException("전원이 없는 환경입니다");
            float seconds = (float)P(p, "seconds", 0);
            if (!PowerGrid.MainsOn)
            {
                // 이미 정전 중: 우리 정전이면 수리 단계를 늘리고 자동 복구 시간도 늘린다.
                if (PowerMinigame.Locked)
                {
                    PowerGame.AddStages(Mathf.Clamp((int)P(p, "stages", 3), 1, 10));
                    if (_powerRestoreAt > 0f && seconds > 0f) { _powerRestoreAt += seconds; _powerSpan = _powerRestoreAt - Time.time; }
                    return $"정전 연장! {PowerGame.ExtendText}";
                }
                // 게임 쪽 정전(눈보라, 직접 내린 차단기 등): 전원은 이미 꺼져 있으니 차단기만 잠그고 미니게임을 건다.
            }
            else PowerGrid.TripMains(false);
            PowerGame.Arm(p, RestorePower); // 미니게임 종류·난이도는 PowerMinigame.Arm이 params에서 읽는다
            if (seconds > 0f) { _powerRestoreAt = Time.time + seconds; _powerSpan = seconds; }
            else _powerRestoreAt = 0f;
            return seconds > 0f ? $"정전! {DonationCrates.Clock(seconds)} 동안 전기가 끊깁니다. 차단기를 고치면 바로 복구" : "정전! 차단기를 고쳐야 전기가 돌아옵니다";
        }

        // 잠금을 풀고 메인 전원을 올린다 (미니게임 성공 또는 자동 복구).
        private void RestorePower()
        {
            _powerRestoreAt = 0f;
            PowerGame.Disarm();
            var main = PowerGrid.FindMain();
            if (main != null && !main.IsOn) main.Toggle();
            _notice("전원이 복구됐습니다", false);
        }

        private void TickPowerOut()
        {
            if (_powerRestoreAt > 0f && Time.time >= _powerRestoreAt) RestorePower();
            // 다른 이유로 전원이 돌아왔으면(게임 이벤트 등) 잠금을 푼다.
            // TripMains 직후 몇 프레임은 아직 켜져 있을 수 있으므로, 한 번 꺼진 걸 본 뒤에만 판단한다.
            if (PowerMinigame.Locked && PowerGrid.HasMain && !PowerGrid.MainsOn) PowerGame.SawOff = true;
            if (PowerMinigame.Locked && PowerGame.SawOff && PowerGrid.HasMain && PowerGrid.MainsOn) { PowerGame.Disarm(); _powerRestoreAt = 0f; }
            PowerGame.Tick(Player);
        }
        // ── 기계 고장 ───────────────────────────────────────────────────
        // 1) 호퍼에 감자가 있으면 게임의 걸림(jam) 고장을 일으킨다. 플레이어가 직접 빼내야 다시 돈다.
        // 2) 비어 있으면 그 기계의 전원 스위치를 내린다. 플레이어가 다시 올려야 한다.
        // ── 수호천사 ────────────────────────────────────────────────────
        private static readonly (string key, string label)[] GuardianTargets =
        {
            ("exhaust", "탈진"), ("carousel", "빙글빙글"), ("drunk", "만취"), ("slippery", "미끌손"), ("cone", "고깔고깔 대작전"), ("rabbit", "나는 토끼"),
        };
        // 결과는 바로 정하지만, 효과 제거와 결과 알림은 연출에서 방패의 결과가 나오는 순간(AngelReveal초)에 한다.
        // 연출 (약 4.6초, tools\angelpreview\angel-hq.html 미리보기와 같은 수식):
        //   0~1.3초  화면이 어두워지고 위에서 빛줄기가 내려온다. 수호천사가 별가루 꼬리를 남기며 나선으로 1바퀴 반 돌고 몸도 휘리릭 돌며 내려온다.
        //   1.3~2초  천사 앞에 파란 방패가 튀어나오고, 결과 직전에 빛이 방패로 모인다.
        //   2초~     성공: 방패가 금빛으로 바뀌며 빛살·충격파·반짝이, 표면을 훑는 광택. "수호 성공!"
        //            실패: 금이 가고 → 붉은 번쩍임과 화면 흔들림 속에 방패가 조각나 떨어지고, 천사는 시무룩하게 위로 날아간다. "와장창!"
        //   끝날 때는 투명해지는 대신 작아지며 사라진다 (반투명으로 겹친 도형의 이음새가 보이지 않게).
        // 직접 만든 Texture2D는 IL2CPP에서 게임이 꺼진 적이 있어서 쓰지 않는다. Texture2D.whiteTexture를 색칠·회전한 사각형만 쓴다.
        private enum AngelResult { None, Success, Fail, Blocked }
        private enum AngelMood { Idle, Happy, Sad }
        private const float AngelEnter = 1.3f, AngelShield = 1.3f, AngelReveal = 2.0f, AngelEnd = 4.6f;
        private float _angelStart = -999f;
        private AngelResult _angelResult;
        private bool _angelRevealed;
        private (string key, string label) _angelPick;
        private struct AngelShard { public float ox, oy, dx, dy, spin, w, h; public bool light; }
        private struct AngelSpark { public float x, y, speed, size, spin; }
        private struct AngelMote { public float x, y, sp, ph; }
        private struct AngelDust { public float dx, dy, s; }
        private readonly List<AngelShard> _angelShards = new List<AngelShard>();
        private readonly List<AngelSpark> _angelSparks = new List<AngelSpark>();
        private readonly List<AngelMote> _angelMotes = new List<AngelMote>();
        private readonly List<AngelDust> _angelDust = new List<AngelDust>();

        // 연출이 진행 중일 때 또 오면 줄을 세우고, 앞의 수호천사가 끝나면 차례로 날아온다.
        // 결과(무엇을 없앨지, 성공/실패)는 그 수호천사가 날아오는 순간의 방해 효과로 정한다.
        private readonly Queue<double> _angelQueue = new Queue<double>();
        private bool AngelBusy => Time.unscaledTime - _angelStart < AngelEnd;

        private string GuardianAngel(JsonElement p)
        {
            double chance = Math.Clamp(P(p, "chance", 0.3), 0.0, 1.0);
            if (AngelBusy || _angelQueue.Count > 0)
            {
                _angelQueue.Enqueue(chance);
                return $"수호천사가 하나 더 옵니다! (대기 {_angelQueue.Count})";
            }
            StartAngel(chance, false);
            return "수호천사가 날아옵니다!";
        }

        // 지금 돌고 있는 방해 룰렛 제목 (없으면 null)과, 그 룰렛을 취소하는 함수. Mod가 연결한다.
        public Func<string> SpinningHarmRoulette;
        public Func<bool> BlockRoulette;
        private double _angelChance;
        private string _angelBlockedTitle;

        // quick: 줄 서 있던 수호천사는 등장(나선 비행)을 건너뛰고 방패 단계부터 바로 시작한다 (0.7초 만에 결과).
        private void StartAngel(double chance, bool quick)
        {
            // 결과는 방패가 결과를 보여 주는 순간(TickAngel)에 그때 상황으로 정한다.
            _angelChance = chance;
            _angelStart = Time.unscaledTime - (quick ? AngelShield : 0f); _angelRevealed = false;
            _angelResult = AngelResult.None;
            _angelShards.Clear(); _angelSparks.Clear(); _angelMotes.Clear(); _angelDust.Clear();
            for (int i = 0; i < 22; i++)
            {
                float a = Random.Range(-Mathf.PI, 0.3f), sp = Random.Range(160f, 460f);
                _angelShards.Add(new AngelShard { ox = Random.Range(-0.4f, 0.4f), oy = Random.Range(-0.4f, 0.4f), dx = Mathf.Cos(a) * sp, dy = Mathf.Sin(a) * sp, spin = Random.Range(-720f, 720f), w = Random.Range(0.08f, 0.2f), h = Random.Range(0.05f, 0.14f), light = Random.value < 0.25f });
            }
            for (int i = 0; i < 26; i++)
            {
                float a = i / 26f * Mathf.PI * 2f + Random.Range(-0.12f, 0.12f);
                _angelSparks.Add(new AngelSpark { x = Mathf.Cos(a), y = Mathf.Sin(a), speed = Random.Range(180f, 380f), size = Random.Range(10f, 22f), spin = Random.Range(-200f, 200f) });
            }
            for (int i = 0; i < 30; i++) _angelMotes.Add(new AngelMote { x = Random.Range(-0.6f, 0.6f), y = Random.value, sp = Random.Range(30f, 80f), ph = Random.Range(0f, 6f) });
            for (int i = 0; i < 18; i++) _angelDust.Add(new AngelDust { dx = Random.Range(-200f, 200f), dy = Random.Range(-60f, 40f), s = Random.Range(8f, 22f) });
        }

        // 연출에서 결과가 나오는 순간 효과를 적용한다 (Tick에서 부른다).
        private void TickAngel()
        {
            // 앞의 수호천사가 끝나면 줄 선 수호천사를 띄운다.
            if (!AngelBusy && _angelQueue.Count > 0)
            {
                StartAngel(_angelQueue.Dequeue(), true);
                _notice(_angelQueue.Count > 0 ? $"다음 수호천사가 날아옵니다! (대기 {_angelQueue.Count})" : "다음 수호천사가 날아옵니다!", false);
                return;
            }
            if (_angelRevealed || Time.unscaledTime - _angelStart < AngelReveal) return;
            _angelRevealed = true;
            // 1순위: 걸려 있는 방해 효과 하나 / 2순위: 지금 돌고 있는 방해 룰렛 / 둘 다 없으면 막을 것이 없음
            var active = new List<(string key, string label)>();
            foreach (var g in GuardianTargets) if (Active(g.key)) active.Add(g);
            if (PowerMinigame.Locked) active.Add(("power", "정전"));
            string spinning = active.Count == 0 ? SpinningHarmRoulette?.Invoke() : null;
            bool lucky = Random.value < _angelChance;
            if (active.Count > 0) { _angelResult = lucky ? AngelResult.Success : AngelResult.Fail; if (lucky) _angelPick = active[Random.Range(0, active.Count)]; }
            else if (spinning != null) { _angelResult = lucky ? AngelResult.Blocked : AngelResult.Fail; _angelBlockedTitle = spinning; }
            else _angelResult = AngelResult.None;
            switch (_angelResult)
            {
                case AngelResult.Blocked:
                    if (BlockRoulette?.Invoke() == true) _notice($"수호 성공! 수호천사가 {_angelBlockedTitle}을 막았습니다!", false);
                    else { _angelResult = AngelResult.None; _notice("수호천사가 둘러봤지만 막아 줄 방해가 없습니다", false); }
                    break;
                case AngelResult.Success:
                    var pick = _angelPick;
                    if (pick.key == "power") { if (PowerMinigame.Locked) RestorePower(); }
                    else _until[pick.key] = Time.time; // 지금 끝낸다. 각 효과의 Tick이 꺼진 것을 보고 원래대로 되돌린다.
                    _log.Msg($"수호천사: {pick.label} 제거");
                    _notice($"수호 성공! 수호천사가 {pick.label}을(를) 없애 주었습니다!", false);
                    break;
                case AngelResult.Fail: _notice("와장창! 수호천사의 방패가 깨졌습니다...", true); break;
                default: _notice("수호천사가 둘러봤지만 막아 줄 방해가 없습니다", false); break;
            }
        }

        // ── 그리기 도우미 ──
        private static Color Col(float r, float g, float b, float a) => new Color(r, g, b, Mathf.Clamp01(a));
        private static void Quad(float cx, float cy, float w, float h, float deg, Color c)
        {
            var m = GUI.matrix;
            if (deg != 0f) GUIUtility.RotateAroundPivot(deg, new Vector2(cx, cy));
            GUI.color = c;
            GUI.DrawTexture(new Rect(cx - w / 2f, cy - h / 2f, w, h), Texture2D.whiteTexture);
            GUI.matrix = m;
        }
        private static void Disc(float cx, float cy, float r, Color c) { for (int i = 0; i < 3; i++) Quad(cx, cy, r * 1.8f, r * 1.8f, i * 30f, c); }
        private static void Disc12(float cx, float cy, float r, Color c) { for (int i = 0; i < 6; i++) Quad(cx, cy, r * 1.85f, r * 1.85f, i * 15f, c); }
        private static void Glow(float cx, float cy, float r, Color col, float a, int n)
        {
            for (int i = n; i >= 1; i--) Disc12(cx, cy, r * i / n, Col(col.r, col.g, col.b, a * (0.6f / n)));
        }
        private static void Ring(float cx, float cy, float r, float th, Color c, int n, float sy = 1f)
        {
            for (int i = 0; i < n; i++)
            {
                float a = i / (float)n * Mathf.PI * 2f;
                Quad(cx + Mathf.Cos(a) * r, cy + Mathf.Sin(a) * r * sy, r * 2f * Mathf.PI / n * 1.25f, th, a * Mathf.Rad2Deg + 90f, c);
            }
        }
        private static void Star(float cx, float cy, float s, float deg, Color c)
        {
            Quad(cx, cy, s, s * 0.18f, deg, c); Quad(cx, cy, s * 0.18f, s, deg, c); Quad(cx, cy, s * 0.5f, s * 0.5f, deg + 45f, c);
        }
        // (px, py)에서 아래로 뻗는 빛줄기
        private static void Ray(float px, float py, float w, float len, float deg, Color c)
        {
            var m = GUI.matrix;
            GUIUtility.RotateAroundPivot(deg, new Vector2(px, py));
            GUI.color = c;
            GUI.DrawTexture(new Rect(px - w / 2f, py, w, len), Texture2D.whiteTexture);
            GUI.matrix = m;
        }
        private static void FullScreen(Color c)
        {
            GUI.color = c;
            GUI.DrawTexture(new Rect(-40f, -40f, Screen.width + 80f, Screen.height + 80f), Texture2D.whiteTexture);
        }

        // ── 천사 ──
        private static void Feather(float x, float y, float len, float w, float deg, float a)
        {
            Quad(x, y, len, w, deg, Col(0.72f, 0.8f, 0.95f, a));
            Quad(x, y, len * 0.94f, w * 0.72f, deg, Col(1f, 1f, 1f, a));
            Quad(x, y, len * 0.5f, w * 0.3f, deg, Col(0.85f, 0.9f, 1f, a * 0.6f));
        }
        private static readonly (int n, float len, float w, float spread, float bas, float off)[] WingRows =
            { (7, 0.62f, 0.12f, 70f, 18f, 0.30f), (6, 0.44f, 0.12f, 60f, 22f, 0.22f), (5, 0.28f, 0.13f, 50f, 28f, 0.15f) };
        private static void Wing(float cx, float cy, float s, int side, float flap, float a)
        {
            foreach (var r in WingRows)
                for (int i = 0; i < r.n; i++)
                {
                    float f = i / (float)(r.n - 1), deg = r.bas + f * r.spread + flap * 14f * (0.4f + f);
                    float rad = deg * Mathf.Deg2Rad, len = s * r.len * (0.75f + 0.35f * f);
                    float px = cx + side * (s * 0.12f + Mathf.Cos(rad) * len * 0.5f + s * r.off * 0.2f);
                    float py = cy - s * 0.02f - Mathf.Sin(rad) * len * 0.5f + f * s * 0.04f;
                    Feather(px, py, len, s * r.w, side > 0 ? -deg : 180f + deg, a);
                }
        }
        private static void DrawAngelHQ(float cx, float cy, float s, float spin, float a, float flap, AngelMood mood)
        {
            var m = GUI.matrix;
            if (spin != 0f) GUIUtility.RotateAroundPivot(spin, new Vector2(cx, cy));
            Glow(cx, cy - s * 0.05f, s * 0.95f, new Color(1f, 0.95f, 0.7f), 0.45f * a, 8);
            Wing(cx, cy, s, -1, flap, a); Wing(cx, cy, s, 1, flap, a);
            for (int i = 0; i < 10; i++) { float f = i / 9f; Quad(cx, cy + s * (0.02f + f * 0.5f), s * Mathf.Lerp(0.26f, 0.52f, f), s * 0.07f, 0f, Col(Mathf.Lerp(1f, 0.9f, f), Mathf.Lerp(1f, 0.92f, f), 0.98f, a)); }
            for (int k = -2; k <= 2; k++) Quad(cx + k * s * 0.07f, cy + s * 0.34f, s * 0.012f, s * 0.34f, k * 3f, Col(0.82f, 0.85f, 0.95f, a * 0.7f));
            Quad(cx, cy + s * 0.56f, s * 0.54f, s * 0.03f, 0f, Col(1f, 0.82f, 0.3f, a));
            Quad(cx - s * 0.12f, cy + s * 0.12f, s * 0.12f, s * 0.24f, 25f, Col(0.95f, 0.96f, 1f, a));
            Quad(cx + s * 0.12f, cy + s * 0.12f, s * 0.12f, s * 0.24f, -25f, Col(0.95f, 0.96f, 1f, a));
            Disc(cx, cy + s * 0.2f, s * 0.045f, Col(1f, 0.86f, 0.74f, a));
            Quad(cx, cy - s * 0.02f, s * 0.3f, s * 0.05f, 0f, Col(1f, 0.8f, 0.25f, a));
            Disc(cx, cy - s * 0.24f, s * 0.17f, Col(1f, 0.82f, 0.38f, a));
            for (int i = 0; i < 7; i++) Disc(cx + (i - 3) * s * 0.045f, cy - s * 0.15f - Mathf.Abs(i - 3) * s * 0.012f, s * 0.05f, Col(1f, 0.8f, 0.35f, a));
            Disc(cx, cy - s * 0.22f, s * 0.13f, Col(1f, 0.88f, 0.76f, a));
            for (int i = 0; i < 5; i++) Disc(cx + (i - 2) * s * 0.05f, cy - s * 0.33f, s * 0.045f, Col(1f, 0.84f, 0.4f, a));
            var ec = Col(0.32f, 0.22f, 0.18f, a);
            for (int sx = -1; sx <= 1; sx += 2)
            {
                float ex = cx + sx * s * 0.05f, ey = cy - s * 0.215f;
                if (mood == AngelMood.Happy) { Quad(ex - s * 0.012f, ey, s * 0.03f, s * 0.012f, 35f, ec); Quad(ex + s * 0.012f, ey, s * 0.03f, s * 0.012f, -35f, ec); }
                else if (mood == AngelMood.Sad) { Quad(ex, ey, s * 0.035f, s * 0.012f, sx * 15f, ec); Quad(ex, ey + s * 0.03f, s * 0.01f, s * 0.03f, 0f, Col(0.5f, 0.75f, 1f, a)); }
                else Disc(ex, ey, s * 0.014f, ec);
                Disc(cx + sx * s * 0.085f, cy - s * 0.18f, s * 0.022f, Col(1f, 0.6f, 0.6f, a * 0.55f));
            }
            if (mood == AngelMood.Sad) Quad(cx, cy - s * 0.165f, s * 0.035f, s * 0.01f, 0f, ec);
            else Quad(cx, cy - s * 0.17f, s * 0.03f, s * 0.01f, 0f, Col(0.8f, 0.35f, 0.35f, a));
            for (int i = 3; i >= 1; i--) Ring(cx, cy - s * 0.48f, s * 0.17f, s * 0.03f * i, Col(1f, 0.9f, 0.4f, a * 0.12f), 36, 0.32f);
            Ring(cx, cy - s * 0.48f, s * 0.17f, s * 0.022f, Col(1f, 0.85f, 0.25f, a), 36, 0.32f);
            Ring(cx, cy - s * 0.48f, s * 0.17f, s * 0.008f, Col(1f, 1f, 0.85f, a), 36, 0.32f);
            GUI.matrix = m;
        }

        // ── 방패 (테두리 3겹 + 볼록한 면 + 날개 십자 문양 + 보석 + 리벳) ──
        private struct ShieldPal { public Color edge, rim, face, hi, gem; }
        private static readonly ShieldPal BlueShield = new ShieldPal { edge = new Color(0.2f, 0.3f, 0.55f), rim = new Color(0.82f, 0.9f, 1f), face = new Color(0.35f, 0.6f, 0.95f), hi = new Color(0.6f, 0.8f, 1f), gem = new Color(0.95f, 0.3f, 0.35f) };
        private static readonly ShieldPal GoldShield = new ShieldPal { edge = new Color(0.6f, 0.38f, 0.05f), rim = new Color(1f, 0.95f, 0.7f), face = new Color(1f, 0.78f, 0.2f), hi = new Color(1f, 0.95f, 0.6f), gem = new Color(0.3f, 0.8f, 1f) };
        private static Color A(Color c, float a) => new Color(c.r, c.g, c.b, Mathf.Clamp01(a));
        private static void ShieldShape(float cx, float cy, float s, Color c, float k)
        {
            Quad(cx, cy - s * 0.12f, s * 1.0f * k, s * 0.72f * k, 0f, c);
            Quad(cx, cy + s * 0.22f, s * 0.74f * k, s * 0.74f * k, 45f, c);
        }
        private static void DrawShieldHQ(float cx, float cy, float s, ShieldPal pal, float a, float tilt = 0f)
        {
            var m = GUI.matrix;
            if (tilt != 0f) GUIUtility.RotateAroundPivot(tilt, new Vector2(cx, cy));
            ShieldShape(cx, cy, s, A(pal.edge, a), 1.08f);
            ShieldShape(cx, cy, s, A(pal.rim, a), 1.0f);
            ShieldShape(cx, cy, s, A(pal.face, a), 0.86f);
            ShieldShape(cx, cy - s * 0.04f, s, A(pal.hi, a * 0.5f), 0.6f);
            Quad(cx, cy + s * 0.02f, s * 0.11f, s * 0.56f, 0f, A(pal.rim, a));
            Quad(cx, cy - s * 0.1f, s * 0.42f, s * 0.11f, 0f, A(pal.rim, a));
            for (int sd = -1; sd <= 1; sd += 2)
                for (int i = 0; i < 3; i++) Quad(cx + sd * s * (0.16f + i * 0.05f), cy - s * (0.04f + i * 0.03f), s * 0.16f, s * 0.05f, sd * (20f + i * 12f), A(pal.rim, a * 0.9f));
            Disc(cx, cy - s * 0.1f, s * 0.06f, A(pal.gem, a));
            Disc(cx - s * 0.015f, cy - s * 0.115f, s * 0.02f, Col(1f, 1f, 1f, a * 0.8f));
            foreach (var (rx, ry) in new[] { (-0.42f, -0.42f), (0.42f, -0.42f), (-0.42f, 0.18f), (0.42f, 0.18f) }) Disc(cx + rx * s, cy + ry * s, s * 0.025f, A(pal.edge, a));
            GUI.matrix = m;
        }

        private GUIStyle _angelText, _angelSub;
        private static float EaseOut(float t) => 1f - Mathf.Pow(1f - t, 3f);
        private static float EaseBack(float t) { const float c = 1.7f; return 1f + (c + 1f) * Mathf.Pow(t - 1f, 3f) + c * Mathf.Pow(t - 1f, 2f); }

        private void DrawAngelFx()
        {
            float t = Time.unscaledTime - _angelStart;
            if (t < 0f || t > AngelEnd) return;
            if (Event.current != null && Event.current.type != EventType.Repaint) return; // 도형이 많아서 그리기 이벤트에서만 그린다
            var old = GUI.color; var oldM = GUI.matrix;
            float SW = Screen.width, SH = Screen.height, u = SH / 1080f, s = 300f * u, cx = SW / 2f, cy = SH * 0.36f;
            float fade = t > AngelEnd - 0.6f ? (AngelEnd - t) / 0.6f : 1f;
            bool rv = t >= AngelReveal && _angelRevealed;
            bool fail = rv && _angelResult == AngelResult.Fail, ok = rv && (_angelResult == AngelResult.Success || _angelResult == AngelResult.Blocked);
            float gt = t - AngelReveal;
            var gold = new Color(1f, 0.93f, 0.6f);

            // 화면 흔들림 (깨질 때)
            if (fail && rv && gt < 0.4f)
            {
                float k0 = (0.4f - gt) / 0.4f;
                GUI.matrix = Matrix4x4.Translate(new Vector3(Mathf.Sin(gt * 90f) * 14f * k0 * u, Mathf.Cos(gt * 70f) * 10f * k0 * u, 0f)) * oldM;
            }

            // 1) 화면이 살짝 어두워지고 위에서 빛줄기가 내려온다, 빛 알갱이가 떠오른다
            float dim = Mathf.Clamp01(t / 0.4f) * fade;
            FullScreen(Col(0.02f, 0.03f, 0.08f, 0.45f * dim));
            float rayFade = fail && rv ? Mathf.Max(0f, 1f - gt * 2f) : 1f;
            for (int i = 0; i < 9; i++)
            {
                float deg = -24f + i * 6f + Mathf.Sin(t * 0.8f + i) * 2f;
                Ray(cx, -40f * u, 28f * u + (i % 3) * 12f * u, SH * 1.1f, deg, Col(1f, 0.93f, 0.65f, (0.05f + 0.03f * Mathf.Sin(t * 2f + i)) * dim * rayFade));
            }
            foreach (var mo in _angelMotes)
            {
                float y = SH - Mathf.Repeat(mo.y * SH + t * mo.sp * u * 3f, SH), x = cx + mo.x * SW * 0.5f + Mathf.Sin(t + mo.ph) * 20f * u;
                Disc(x, y, 3f * u, Col(1f, 0.95f, 0.7f, 0.5f * dim * (0.5f + 0.5f * Mathf.Sin(t * 3f + mo.ph))));
            }

            // 2) 등장: 나선으로 1바퀴 반 돌며 내려오고 몸도 휘리릭
            float k = Mathf.Clamp01(t / AngelEnter), e = EaseOut(k);
            float orbitR = (1f - e) * SH * 0.42f, ang = e * Mathf.PI * 3f + Mathf.PI * 0.5f;
            float ax = cx + Mathf.Cos(ang) * orbitR, ay = cy + Mathf.Sin(ang) * orbitR * 0.55f + Mathf.Sin(t * 2.2f) * 6f * u;
            if (k < 1f)
                for (int i = 1; i <= 14; i++)
                {
                    float b = Mathf.Max(0f, e - i * 0.022f), r2 = (1f - b) * SH * 0.42f, a2 = b * Mathf.PI * 3f + Mathf.PI * 0.5f, f = 1f - i / 15f;
                    float tx = cx + Mathf.Cos(a2) * r2, ty = cy + Mathf.Sin(a2) * r2 * 0.55f;
                    Glow(tx, ty, s * 0.12f * f, gold, 0.5f * f, 3);
                    Star(tx, ty, s * 0.09f * f, t * 300f + i * 40f, Col(1f, 1f, 0.85f, 0.8f * f));
                }
            if (k >= 1f && t < AngelEnter + 0.35f) { float p = (t - AngelEnter) / 0.35f; Ring(cx, cy, s * (0.3f + p), s * 0.03f * (1f - p), Col(1f, 0.95f, 0.7f, 0.8f * (1f - p)), 48); }
            var mood = rv ? (ok ? AngelMood.Happy : fail ? AngelMood.Sad : AngelMood.Idle) : AngelMood.Idle;
            float leave = fail && rv ? Mathf.Pow(Mathf.Clamp01((gt - 0.7f) / 1.2f), 2f) : 0f;
            float outK = Mathf.Clamp01((t - (AngelEnd - 0.5f)) / 0.5f), shrink = 1f - outK * outK;
            if (outK > 0f && outK < 1f && !fail)
                for (int i = 0; i < 8; i++) { float a = i / 8f * Mathf.PI * 2f, d = outK * s * 0.9f; Star(ax + Mathf.Cos(a) * d, ay + Mathf.Sin(a) * d, s * 0.1f * (1f - outK), outK * 200f, Col(1f, 0.95f, 0.7f, 1f - outK)); }
            DrawAngelHQ(ax, ay - leave * SH * 0.7f, s * Mathf.Lerp(0.3f, 1f, e) * shrink, (1f - e) * 540f + leave * 40f, 1f, Mathf.Sin(t * (k < 1f ? 22f : 9f)), mood);

            // 3) 방패
            float sx = cx, sy = cy + s * 0.72f;
            if (t > AngelShield)
            {
                float sk = Mathf.Clamp01((t - AngelShield) / 0.45f), pop = EaseBack(sk);
                float ss = s * 0.62f * pop * shrink;
                if (!rv)
                {
                    Glow(sx, sy, ss * 1.1f, new Color(0.5f, 0.75f, 1f), 0.35f * fade, 5);
                    DrawShieldHQ(sx, sy, ss, BlueShield, 1f, Mathf.Sin(t * 3f) * 3f);
                    if (t > AngelReveal - 0.25f) { float q = (t - (AngelReveal - 0.25f)) / 0.25f; Ring(sx, sy, ss * (1.4f - q * 0.8f), ss * 0.04f, Col(1f, 1f, 1f, 0.6f * q), 40); }
                }
                else if (ok)
                {
                    float pulse = 0.5f + 0.5f * Mathf.Sin(gt * 9f);
                    for (int i = 0; i < 12; i++) Ray(sx, sy, ss * 0.14f, ss * 2.4f, i * 30f + gt * 40f, Col(1f, 0.88f, 0.4f, 0.16f * fade));
                    Glow(sx, sy, ss * (1.5f + pulse * 0.15f), new Color(1f, 0.85f, 0.3f), 0.7f * fade, 7);
                    if (gt < 0.7f) { float p = gt / 0.7f; Ring(sx, sy, ss * (0.6f + p * 2.2f), ss * 0.08f * (1f - p), Col(1f, 0.95f, 0.6f, 0.9f * (1f - p)), 56); }
                    DrawShieldHQ(sx, sy, ss * (1f + 0.04f * pulse), GoldShield, 1f);
                    // 표면을 훑고 지나가는 광택 (방패 영역으로 잘라서 그린다)
                    float sw = Mathf.Repeat(gt * 0.9f, 1.4f) - 0.2f;
                    if (sw >= 0f && sw <= 1f)
                    {
                        var clip = new Rect(sx - ss * 0.5f, sy - ss * 0.48f, ss, ss * 1.2f);
                        GUI.BeginGroup(clip);
                        Quad(sx - ss * 0.7f + sw * ss * 1.4f - clip.x, sy - clip.y, ss * 0.12f, ss * 1.6f, 25f, Col(1f, 1f, 1f, 0.55f * fade));
                        GUI.EndGroup();
                    }
                    foreach (var spk in _angelSparks)
                    {
                        float d = spk.speed * gt * u * (1f - gt * 0.15f), a = Mathf.Clamp01(1f - gt / 2.2f) * fade;
                        Star(sx + spk.x * d, sy + spk.y * d - gt * 30f * u, spk.size * u * (1f - gt * 0.25f), spk.spin * gt, Col(1f, 0.96f, 0.7f, a));
                    }
                }
                else if (fail)
                {
                    if (gt < 0.18f)
                    {
                        // 금이 가는 순간
                        DrawShieldHQ(sx, sy, ss, BlueShield, 1f);
                        var cr = Col(0.1f, 0.12f, 0.2f, 1f);
                        float grow = Mathf.Clamp01(gt / 0.12f);
                        foreach (var (x, y, l, d) in new[] { (0f, -0.1f, 0.35f, 60f), (0.05f, 0.05f, 0.3f, -40f), (-0.08f, 0.1f, 0.28f, 120f), (0.1f, -0.2f, 0.22f, 10f), (-0.12f, -0.18f, 0.25f, 160f) })
                            Quad(sx + x * ss, sy + y * ss, l * ss * grow, ss * 0.025f, d, cr);
                    }
                    else
                    {
                        float q = gt - 0.18f;
                        if (q < 0.22f) FullScreen(Col(1f, 0.25f, 0.2f, 0.4f * (1f - q / 0.22f)));
                        if (q < 0.3f) Ring(sx, sy, ss * (0.4f + q * 3f), ss * 0.06f * (1f - q / 0.3f), Col(1f, 0.7f, 0.6f, 1f - q / 0.3f), 40);
                        foreach (var sh in _angelShards)
                        {
                            float px = sx + sh.ox * ss + sh.dx * q * u, py = sy + sh.oy * ss + sh.dy * q * u + 900f * u * q * q, a = Mathf.Clamp01(1f - q / 1.6f) * fade;
                            var face = sh.light ? new Color(0.82f, 0.9f, 1f) : new Color(0.35f, 0.6f, 0.95f);
                            Quad(px, py, ss * sh.w, ss * sh.h, sh.spin * q, Col(0.2f, 0.3f, 0.55f, a));
                            Quad(px, py, ss * sh.w * 0.8f, ss * sh.h * 0.7f, sh.spin * q, A(face, a));
                            Quad(px - ss * sh.w * 0.15f, py - ss * sh.h * 0.1f, ss * sh.w * 0.3f, ss * sh.h * 0.2f, sh.spin * q, Col(1f, 1f, 1f, a * 0.7f));
                        }
                        foreach (var du in _angelDust) Disc(sx + du.dx * q * u * 1.5f, sy + du.dy * q * u + 40f * u * q, du.s * u * (1f + q), Col(0.75f, 0.8f, 0.9f, 0.35f * Mathf.Clamp01(1f - q) * fade));
                    }
                }
                else DrawShieldHQ(sx, sy, ss, BlueShield, 1f, Mathf.Sin(t * 3f) * 3f);
            }

            // 4) 글자 (테두리 + 그림자, 실패는 흔들림)
            if (rv)
            {
                _angelText ??= new GUIStyle(GUI.skin.label) { fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false, clipping = TextClipping.Overflow };
                _angelSub ??= new GUIStyle(_angelText);
                float pop = gt < 0.15f ? Mathf.Lerp(0.4f, 1.25f, gt / 0.15f) : Mathf.Lerp(1.25f, 1f, Mathf.Clamp01((gt - 0.15f) / 0.25f));
                string text = ok ? "수호 성공!" : fail ? "와장창!" : "막을 방해가 없어요";
                string sub = _angelResult == AngelResult.Blocked ? "방해 룰렛을 막아냈습니다" : ok ? "방해 효과를 막아냈습니다" : fail ? "방패가 깨졌습니다..." : "수호천사가 주위를 둘러봅니다";
                var col = ok ? new Color(1f, 0.88f, 0.3f) : fail ? new Color(1f, 0.42f, 0.36f) : new Color(0.85f, 0.92f, 1f);
                float ty = cy + s * 1.42f, jx = fail && gt < 0.5f ? Mathf.Sin(gt * 80f) * 5f * u : 0f;
                _angelText.fontSize = Mathf.Max(8, Mathf.RoundToInt(72f * u * pop));
                var r = new Rect(0f, ty - 60f * u, SW, 120f * u);
                foreach (var (ox, oy) in new[] { (-3f, 0f), (3f, 0f), (0f, -3f), (0f, 3f), (-2f, -2f), (2f, 2f), (2f, -2f), (-2f, 2f) })
                {
                    GUI.color = Col(0.08f, 0.05f, 0.02f, 0.9f * fade);
                    GUI.Label(new Rect(r.x + jx + ox * u * 1.4f, r.y + oy * u * 1.4f, r.width, r.height), text, _angelText);
                }
                GUI.color = Col(0f, 0f, 0f, 0.5f * fade);
                GUI.Label(new Rect(r.x + jx + 5f * u, r.y + 6f * u, r.width, r.height), text, _angelText);
                GUI.color = A(col, fade);
                GUI.Label(new Rect(r.x + jx, r.y, r.width, r.height), text, _angelText);
                _angelSub.fontSize = Mathf.Max(8, Mathf.RoundToInt(28f * u));
                GUI.color = Col(0f, 0f, 0f, 0.7f * fade * Mathf.Clamp01(gt / 0.3f));
                GUI.Label(new Rect(2f * u, ty + 44f * u + 2f * u, SW, 40f * u), sub, _angelSub);
                GUI.color = Col(1f, 1f, 1f, 0.85f * fade * Mathf.Clamp01(gt / 0.3f));
                GUI.Label(new Rect(0f, ty + 44f * u, SW, 40f * u), sub, _angelSub);
            }
            GUI.matrix = oldM; GUI.color = old;
        }

        // 지금 쓸 수 없는 효과 (서버가 룰렛에서 뺀다). 메인 스레드에서만 부른다.
        //   machineBreak: 고장낼 수 있는 기계가 없음 / powerOut: 메인 전원이 없는 초반
        public static List<string> Unavailable()
        {
            var list = new List<string>();
            bool machine = false;
            try
            {
                foreach (var m in PotatoPeelMachine.AllInScene())
                {
                    if (m == null || !m.isActiveAndEnabled) continue;
                    if (m.IsJammed || m.Head() != null) { machine = true; break; }
                    var sw = PowerGrid.FindSwitchFor(m);
                    if (sw != null && sw.IsOn) { machine = true; break; }
                }
            }
            catch { machine = true; } // 확인하다 오류가 나면 빼지 않는다
            if (!machine) list.Add("machineBreak");
            try { if (!PowerGrid.HasMain) list.Add("powerOut"); } catch { }
            return list;
        }

        private string BreakMachines()
        {
            int jammed = 0, unpowered = 0;
            foreach (var m in PotatoPeelMachine.AllInScene())
            {
                if (m == null || !m.isActiveAndEnabled) continue;
                if (m.IsJammed) { jammed++; continue; }
                var head = m.Head();
                if (head != null && m.TryJam(head)) { jammed++; continue; }
                var sw = PowerGrid.FindSwitchFor(m);
                if (sw == null || !sw.IsOn) continue;
                if (sw.IsMain) PowerGrid.TripMains(false); else sw.Toggle();
                unpowered++;
            }
            if (jammed + unpowered == 0) throw new InvalidOperationException("고장낼 수 있는 기계가 없습니다.");
            return jammed > 0 ? "기계 고장! 걸린 감자를 빼내야 합니다" : "기계 고장! 전원이 내려갔습니다";
        }

        // ── 강아지 부스터 ───────────────────────────────────────────────
        // 강아지가 있으면 강아지를, 없으면 깎는 기계를 빠르게 한다.
        private string StartPuppyBoost(JsonElement p)
        {
            float factor = Math.Max(1.01f, (float)P(p, "factor", 3));
            var puppy = Object.FindFirstObjectByType<PuppyCompanion>();
            bool already = Active("puppy");
            StartTimed("puppy", p, 60);
            if (already) return "강아지 부스터 연장!";
            if (puppy != null)
            {
                _puppy = puppy;
                _pMouth = puppy.mouthPeelSeconds; _pWalk = puppy.walkSpeed; _pTrot = puppy.trotSpeed; _pDrain = puppy.energyDrainPerSecond; _pFetch = puppy.fetchEnergyCost;
                puppy.mouthPeelSeconds = _pMouth / factor; puppy.walkSpeed = _pWalk * factor; puppy.trotSpeed = _pTrot * factor;
                puppy.energyDrainPerSecond = 0f; puppy.fetchEnergyCost = 0f;
                return $"강아지 부스터! {P(p, "seconds", 60):0}초 동안 강아지가 빨라집니다";
            }
            foreach (var m in PotatoPeelMachine.AllInScene())
            {
                if (m == null) continue;
                _boostedMachines.Add((m, m._secondsPerPotato));
                m._secondsPerPotato /= factor;
            }
            if (_boostedMachines.Count == 0) { _until.Remove("puppy"); throw new InvalidOperationException("강아지도 기계도 없습니다."); }
            return $"강아지 부스터! (강아지가 없어 기계가 {P(p, "seconds", 60):0}초 동안 빨라집니다)";
        }

        private void TickPuppy()
        {
            if (Active("puppy") || (_puppy == null && _boostedMachines.Count == 0)) return;
            if (_puppy != null)
            {
                _puppy.mouthPeelSeconds = _pMouth; _puppy.walkSpeed = _pWalk; _puppy.trotSpeed = _pTrot;
                _puppy.energyDrainPerSecond = _pDrain; _puppy.fetchEnergyCost = _pFetch;
                _puppy = null;
            }
            foreach (var (m, s) in _boostedMachines) if (m != null) m._secondsPerPotato = s;
            _boostedMachines.Clear();
        }

        // ── 나는 토끼 ───────────────────────────────────────────────────
        // 앞으로 걷는 힘을 직접 더하고(W), 땅에 닿을 때마다 점프한다(스페이스바). 마우스로 방향은 바꿀 수 있다.
        private float _nextHop;
        private bool _hopKkang = true;
        private PeelSession _peel;

        // ── 빙글빙글 ────────────────────────────────────────────────────
        // 제자리(이동 속도 0)에서 초당 degreesPerSecond도 돌면서, 시선이 위아래로 bobDegrees도만큼 출렁인다(초당 bobPerSecond번).
        // 위아래 흔들림은 지난 프레임 대비 변화량만 더하고, 끝나면 남은 만큼 빼서 원래 시선으로 돌아온다.
        private float _carouselPitch, _carouselT;
        private void TickCarousel(Player player, float dt)
        {
            var look = player?.Look;
            if (look == null) { _carouselPitch = 0f; return; }
            bool on = Active("carousel");
            float target = 0f;
            if (on)
            {
                var cp = _params["carousel"];
                look.AddYaw((float)P(cp, "degreesPerSecond", 240) * dt);
                _carouselT += dt;
                float amp = Mathf.Clamp((float)P(cp, "bobDegrees", 15), 0f, 60f);
                float freq = Mathf.Clamp((float)P(cp, "bobPerSecond", 1.2), 0f, 5f);
                target = amp * Mathf.Sin(_carouselT * freq * Mathf.PI * 2f);
            }
            else _carouselT = 0f;
            if (Mathf.Abs(target - _carouselPitch) < 0.0001f) return;
            look.SetRotation(look.Yaw, look.Pitch + (target - _carouselPitch));
            _carouselPitch = target;
        }
        private void TickRabbit(Player player)
        {
            if (!Active("rabbit") || player == null || PowerGame.IsOpen || GrantMenu.IsOpen) return;
            // 감자를 깎는 중이면 다음 점프 순간에 깎기를 풀어 버린다 (PeelSession.ForceEnd).
            if (_peel == null) _peel = Object.FindFirstObjectByType<PeelSession>();
            if (_peel != null && _peel.IsActive && _peel.Current != null)
            {
                if (Time.time >= _nextHop)
                {
                    _peel.ForceEnd();
                    _nextHop = Time.time + 0.3f;
                    ShowBubble(_hopKkang ? "깡충!" : "껑충!", _hopKkang ? new Color(0.25f, 0.6f, 0.2f) : new Color(0.9f, 0.45f, 0.1f), 0.8f);
                    _hopKkang = !_hopKkang;
                    _notice("깡충! 토끼라서 감자를 놓쳤습니다", true);
                }
                return;
            }
            var mv = player.Move;
            if (mv == null || mv.Suspended) return;
            var fwd = player.Transform.forward; fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) return;
            fwd.Normalize();
            var cc = mv._controller;
            if (cc != null && cc.enabled) cc.Move(fwd * mv.moveSpeed * Time.deltaTime);
            if (mv.IsGrounded && Time.time >= _nextHop)
            {
                _nextHop = Time.time + 0.3f;
                mv.QueueJump();
                ShowBubble(_hopKkang ? "깡충!" : "껑충!", _hopKkang ? new Color(0.25f, 0.6f, 0.2f) : new Color(0.9f, 0.45f, 0.1f), 0.8f);
                _hopKkang = !_hopKkang;
            }
        }

        // ── 마당에 쌓인 감자 / 붓는 중인 감자 ─────────────────────────────
        // 문 해금 전에 받은 감자 개수 증가는 YardStack에 모아 둔다 (UserData\PotatoDonationYard.txt, 숫자 하나. 게임을 껐다 켜도 남는다).
        // 문이 열리면 한꺼번에 _pour로 옮겨서 붓는다. 많아도 천천히 붓는다 (렉 방지):
        //   - 한 프레임에 최대 _pourRate개, 그리고 PourBudgetMs ms까지만.
        //   - 프레임이 느려지면(40fps 아래) _pourRate를 절반으로 줄이고, 부드러우면 조금씩 올린다 (PourMinRate~PourMaxRate).
        //   - 굴러가는 알갱이가 한도의 70%를 넘으면 그 프레임은 쉬어서 물리 계산이 밀리지 않게 한다.
        //   60fps에서 초당 약 1,000~2,400개 → 5만 개는 30초~1분쯤 걸린다.
        private static int _pour, _yardStack = -1;
        private const double PourBudgetMs = 1.0;
        private const int PourMinRate = 4, PourMaxRate = 40;
        private static float _pourRate = 16f;
        private static PotatoPileActivator _pourAct;
        private static string YardFile => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PotatoDonationYard.txt");
        public static int YardStack
        {
            get
            {
                if (_yardStack < 0)
                {
                    try { _yardStack = System.IO.File.Exists(YardFile) && int.TryParse(System.IO.File.ReadAllText(YardFile).Trim(), out int v) ? Math.Max(0, v) : 0; }
                    catch { _yardStack = 0; }
                }
                return _yardStack;
            }
        }
        private static void AddYardStack(int n)
        {
            _yardStack = Math.Max(0, YardStack + n);
            try { System.IO.File.WriteAllText(YardFile, _yardStack.ToString()); } catch (Exception e) { MelonLoader.MelonLogger.Warning($"[PotatoDonation] 마당 감자 저장 실패: {e.Message}"); }
        }
        private static bool YardOpen => Object.FindFirstObjectByType<PotatoPileActivator>()?.PileOpen ?? false;

        private static int RangeCount(JsonElement p, long amount)
        {
            double lo = P(p, "min", P(p, "count", 10)), hi = P(p, "max", lo);
            if (hi < lo) (lo, hi) = (hi, lo);
            int n = (int)Math.Round(lo + Random.value * (hi - lo));
            return Math.Max(1, (int)Math.Min(int.MaxValue / 4, (long)n * Math.Max(1, amount)));
        }

        private float _yardCheckAt;
        private void TickYard()
        {
            if (Time.time >= _yardCheckAt)
            {
                _yardCheckAt = Time.time + 1f;
                if (YardStack > 0 && YardOpen)
                {
                    int n = YardStack;
                    AddYardStack(-n);
                    _pour += n;
                    _notice($"마당 문이 열렸습니다! 쌓여 있던 감자 {n:N0}개가 쏟아집니다", false);
                }
            }
            if (_pour <= 0) return;
            if (_pourAct == null) _pourAct = Object.FindFirstObjectByType<PotatoPileActivator>(); // 매 프레임 찾지 않는다
            var act = _pourAct;
            var pile = act?.PileRenderer;
            if (act == null || pile == null || !act.PileOpen) return;
            // 프레임 상태에 맞춰 붓는 양을 조절한다.
            float dt = Time.unscaledDeltaTime;
            if (dt > 1f / 40f) _pourRate = Mathf.Max(PourMinRate, _pourRate * 0.5f);
            else if (dt < 1f / 55f) _pourRate = Mathf.Min(PourMaxRate, _pourRate + 1f);
            int awakeMax = pile.maxAwakeGrains;
            if (awakeMax > 0 && pile.GrainCount > awakeMax * 0.7f) return; // 굴러가는 알갱이가 많으면 이번 프레임은 쉰다
            var b = pile.PileBounds;
            var data = pile.Data;
            int budget = Mathf.Max(1, (int)_pourRate);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (_pour > 0 && budget-- > 0 && sw.Elapsed.TotalMilliseconds < PourBudgetMs)
            {
                var pos = new Vector3(Mathf.Lerp(b.min.x, b.max.x, Random.Range(0.2f, 0.8f)), b.max.y - 0.05f, Mathf.Lerp(b.min.z, b.max.z, Random.Range(0.2f, 0.8f)));
                float scale = data != null ? Random.Range(data.MinScale, data.MaxScale) : 1f;
                act.RegisterDetached(1);
                if (!act.SpawnGrain(pos, Random.rotation, scale, act.RandomVariant(), Vector3.down * 0.5f)) { act.WriteOffDetached(1); break; } // 알갱이 한도: 다음 프레임에 이어서
                _pour--;
            }
        }

        // 마당에 쌓인 감자 수를 화면 왼쪽에 띄운다 (문 해금 전에만).
        private GUIStyle _yardStyle, _yardSub;
        private void DrawYardStack()
        {
            int n = _yardStack < 0 ? YardStack : _yardStack;
            if (n <= 0) return;
            _yardStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Overflow };
            _yardSub ??= new GUIStyle(_yardStyle) { fontSize = 14, fontStyle = FontStyle.Normal };
            // 두 줄: 개수 / 안내. 글자 길이에 맞춰 상자 폭을 정한다 (숫자가 커져도 잘리지 않게).
            string line1 = $"마당에 쌓인 감자 : {n:N0}개", line2 = "문이 열리면 한꺼번에 쏟아집니다";
            float textW = Mathf.Max(_yardStyle.CalcSize(new GUIContent(line1)).x, _yardSub.CalcSize(new GUIContent(line2)).x);
            var r = new Rect(24f, Screen.height * 0.30f + 108f, textW + 28f, 54f);
            var old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.72f);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = new Color(0.98f, 0.85f, 0.45f);
            GUI.Label(new Rect(r.x + 14f, r.y + 4f, textW + 4f, 26f), line1, _yardStyle);
            GUI.color = new Color(1f, 1f, 1f, 0.8f);
            GUI.Label(new Rect(r.x + 14f, r.y + 28f, textW + 4f, 22f), line2, _yardSub);
            GUI.color = old;
        }
        // ── 감자 증감 ───────────────────────────────────────────────────
        // 다 깎은 감자 수의 percent%만큼 늘리거나 줄인다 (최소 1개).
        // 늘릴 때: 더미는 처음 크기 이상으로 다시 쌓을 수 없어서, 감자 자루·집게 크레인과 같은 방식으로
        //          더미 위에 감자를 쏟아붓는다 (RegisterDetached + SpawnGrain). 대기열 없이 바로 전부 떨어뜨린다.
        // 줄일 때: 더미에서 덜어낸다 (CullPile).
        // 한 번에 늘리거나 줄일 수 있는 감자 수 상한 (UserData\PotatoDonation.json의 MaxPotatoesPerEvent, 기본 500).
        // 후반 세이브는 다 깎은 감자가 수만~수십만 개라서 퍼센트만 쓰면 한 번에 수만 개가 쏟아진다.
        public static int MaxPotatoesPerEvent = 500;

        public static int ChangePile(int sign, double percent)
        {
            int peeled = PotatoTracker.Instance?.PeeledCount ?? 0;
            int delta = Math.Max(1, (int)Math.Round(peeled * percent / 100.0));
            return ChangePileBy(sign, Math.Min(delta, Math.Max(1, MaxPotatoesPerEvent)));
        }

        // 개수를 직접 지정해서 늘리거나 줄인다. 늘릴 때는 대기열 없이 그 자리에서 전부 떨어뜨린다.
        public static int ChangePileBy(int sign, int delta)
        {
            var act = Object.FindFirstObjectByType<PotatoPileActivator>();
            var pile = act?.PileRenderer;
            if (act == null || pile == null) throw new InvalidOperationException("감자 더미를 찾지 못했습니다.");
            delta = Math.Max(1, delta);
            if (sign > 0) return SpawnNow(act, pile, delta);
            int before = pile.Count;
            act.CullPile(Math.Max(0, before - delta));
            return Math.Max(0, before - pile.Count);
        }

        private static bool _grainDiagLogged;

        // 감자 count개를 바로 만든다.
        // 마당 더미가 열려 있으면 더미 위에 알갱이로 붓는다 (RegisterDetached + SpawnGrain, 감자 자루·집게 크레인과 같은 방식).
        // 더미가 닫혀 있거나(실내) 알갱이 한도가 차서 붓기가 실패하면 플레이어 앞에 물리 감자로 떨어뜨린다.
        private static int SpawnNow(PotatoPileActivator act, PotatoPileRenderer pile, int count)
        {
            var b = pile.PileBounds;
            var data = pile.Data;
            var player = Player;
            bool pileOpen = act.PileOpen;
            int made = 0, failed = 0;
            for (int i = 0; i < count; i++)
            {
                var pos = new Vector3(Mathf.Lerp(b.min.x, b.max.x, Random.Range(0.25f, 0.75f)), b.max.y - 0.05f, Mathf.Lerp(b.min.z, b.max.z, Random.Range(0.25f, 0.75f)));
                float scale = data != null ? Random.Range(data.MinScale, data.MaxScale) : 1f;
                act.RegisterDetached(1);
                if (pileOpen && act.SpawnGrain(pos, Random.rotation, scale, act.RandomVariant(), Vector3.down * 0.5f)) { made++; continue; }

                if (!_grainDiagLogged)
                {
                    _grainDiagLogged = true;
                    MelonLoader.MelonLogger.Msg($"[PotatoDonation] 더미 위 붓기 불가 → 플레이어 앞에 떨어뜨립니다 (PileOpen={act.PileOpen}, GrainsEnabled={pile.GrainsEnabled}, FieldReady={pile.FieldReady}, Grains={pile.GrainCount}/{pile.maxAwakeGrains})");
                }
                Vector3 at = player != null
                    ? player.Transform.position + player.Transform.forward * 1.3f + Vector3.up * 2.2f + new Vector3(Random.Range(-0.6f, 0.6f), Random.Range(0f, 1.2f), Random.Range(-0.6f, 0.6f))
                    : pos;
                PotatoInstance real = null;
                try { real = act.SpawnFromDetached(at, Random.rotation, scale, act.RandomVariant()); } catch (Exception e) { MelonLoader.MelonLogger.Warning($"[PotatoDonation] 감자 생성 오류: {e.Message}"); }
                if (real == null) { act.WriteOffDetached(1); failed++; }
                else made++;
            }
            if (failed > 0) MelonLoader.MelonLogger.Warning($"[PotatoDonation] 감자 {failed}/{count}개를 추가하지 못했습니다 (더미 범위 {b}).");
            return made;
        }
    }

    // 눈 효과 중에는 게임이 눈을 끄지 못하게 한다.
    [HarmonyPatch(typeof(SnowStorm), nameof(SnowStorm.SetEmission))]
    internal static class SnowEmissionPatch
    {
        private static void Prefix(ref bool on) { if (Effects.ForceSnow) on = true; }
    }
}

// ── 화염방사기 해금 패치 ────────────────────────────────────────────────
// grantFlamethrower / blizzard 효과가 켜져 있는 동안 IsToolUnlocked(Flamethrower)가 항상 true를 반환한다.
// UpgradeManager.IsToolUnlocked과 PlayerToolSwitcher.IsUnlocked 두 곳을 모두 패치한다.
namespace PotatoDonation
{
    [HarmonyPatch(typeof(UpgradeManager), nameof(UpgradeManager.IsToolUnlocked))]
    internal static class FlamethrowerToolUnlockedPatch
    {
        private static void Postfix(PlayerTool tool, ref bool __result)
        {
            if (tool == PlayerTool.Flamethrower && Effects.ForceFlamethrowerUnlocked) __result = true;
        }
    }

    [HarmonyPatch(typeof(PlayerToolSwitcher), "IsUnlocked")]
    internal static class FlamethrowerSwitcherUnlockedPatch
    {
        private static void Postfix(PlayerTool tool, ref bool __result)
        {
            if (tool == PlayerTool.Flamethrower && Effects.ForceFlamethrowerUnlocked) __result = true;
        }
    }

}











