using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MelonLoader;
using UnityEngine;
using Il2CppPotatoPeeler;
using UnityEngine.InputSystem;

[assembly: MelonInfo(typeof(PotatoDonation.Mod), "PotatoDonation", "0.7.0", "Potato Please Central")]
[assembly: MelonGame("GoldenHorn", "PotatoPlease")]

namespace PotatoDonation
{
    // 후원 중앙서버(d:\Potato Please\server)에 롱 폴링으로 연결해서 후원 보상을 게임에 적용한다.
    public class Mod : MelonMod
    {
        public const string GameId = "potato-please";

        private Config _config;
        private HttpClient _http;
        private CancellationTokenSource _cts;
        private readonly ConcurrentQueue<JsonElement> _jobs = new ConcurrentQueue<JsonElement>();
        private readonly Roulette _roulette = new Roulette(); // 랜덤 룰렛 연출 (Roulette.cs)
        private readonly System.Collections.Generic.List<JsonElement> _held = new System.Collections.Generic.List<JsonElement>(); // 받은 순서대로 기다리는 작업

        private static bool IsGuardianJob(JsonElement job)
        {
            if (!job.TryGetProperty("rewards", out var rs) || rs.ValueKind != JsonValueKind.Array) return false;
            foreach (var r in rs.EnumerateArray())
                if (r.TryGetProperty("rewardType", out var rt) && rt.GetString() == "guardianAngel" && !r.TryGetProperty("roulette", out _)) return true;
            return false;
        }
        private readonly ConcurrentQueue<(string kind, string message)> _notices = new ConcurrentQueue<(string, string)>();
        private string _status = "시작 전";
        private Effects _effects;
        private volatile bool _inGame;
        private float _nextInGameCheck;

        public override void OnInitializeMelon()
        {
            _messages = new MessageFeed(LoggerInstance);
            _grantMenu = CreateGrantMenu();
            _effects = new Effects(LoggerInstance, ShowNotice);
            _config = Config.LoadOrCreate(LoggerInstance);
            _effects.Crates = new DonationCrates(LoggerInstance, ShowNotice, _config);
            // 수호천사가 지금 돌고 있는 방해 룰렛을 막을 수 있게 연결한다.
            _effects.SpinningHarmRoulette = () => _roulette.Busy && !_roulette.Done && _roulette.Title.Contains("방해") ? _roulette.Title : null;
            _effects.BlockRoulette = () =>
            {
                if (!_roulette.Busy) return false;
                var blocked = _roulette.Take();
                string id = blocked.GetProperty("id").GetString();
                LoggerInstance.Msg("수호천사가 방해 룰렛을 막음");
                SendAck(id, "FAILED", "수호천사가 막음 (지급 안 함)");
                return true;
            };
            Effects.MaxPotatoesPerEvent = _config.MaxPotatoesPerEvent;
            PuzzlePhotos.Enabled = _config.PuzzlePhotos;
            if (string.IsNullOrWhiteSpace(_config.ServerUrl))
            {
                LoggerInstance.Warning("UserData\\PotatoDonation.json 에 ServerUrl(후원 서버 주소)을 넣고 게임을 다시 시작하세요.");
                return;
            }
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) }; // 롱 폴링 대기(25초)보다 길게
            _cts = new CancellationTokenSource();
            Task.Run(() => RunAgent(_cts.Token));
        }

        // 연결 토큰이 없으면(공용 설치 파일) 서버에 스스로 가입해서 토큰을 받아 설정 파일에 저장한 뒤 폴링을 시작한다.
        // 관리자 승인은 없다. 스트리머가 F9로 SOOP 로그인을 하면 바로 후원이 연결된다.
        private volatile bool _registering, _tokenRevoked;
        private async Task RunAgent(CancellationToken ct)
        {
            // 폴링 중 토큰이 서버에 없다고 나오면(운영자 삭제, uninstall, 다른 서버 토큰 등) 스스로 복구한다:
            // 토큰과 저장된 SOOP 연결을 지우고, 연결 창을 끄고, 새로 가입한 뒤 다시 폴링한다. 스트리머는 F9로 다시 로그인하면 된다.
            while (!ct.IsCancellationRequested)
            {
                await RegisterAndPoll(ct);
                if (!_tokenRevoked || ct.IsCancellationRequested) return;
                _tokenRevoked = false;
                LoggerInstance.Warning("서버에 이 게임의 연결 토큰이 없습니다 (삭제됨). 토큰을 지우고 다시 등록합니다.");
                _notices.Enqueue(("error", "후원 연동 정보가 서버에서 삭제되어 다시 등록했습니다. F9를 눌러 SOOP 로그인을 다시 해 주세요."));
                try { StopLinkEdge(wait: false); } catch { }
                _config.AgentToken = ""; _config.LinkPageUrl = null; _config.Save();
                _linkFirstCheck = true; _approval = null;
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); } catch (OperationCanceledException) { return; }
            }
        }

        private async Task RegisterAndPoll(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_config.AgentToken))
            {
                _registering = true;
                LoggerInstance.Msg($"연결 토큰이 없어 후원 서버에 가입합니다: {_config.ServerUrl}");
                int wait = 10;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var doc = await Post("/api/agent/register", new { game = GameId }, ct);
                        _config.AgentToken = doc.RootElement.GetProperty("agentToken").GetString();
                        _config.LinkPageUrl = null;
                        _config.Save();
                        LoggerInstance.Msg("후원 서버 가입 완료. 연결 토큰을 저장했습니다.");
                        _notices.Enqueue(("info", "후원 서버에 등록했습니다. F9를 눌러 SOOP 로그인을 하면 바로 후원이 연결됩니다."));
                        break;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception e)
                    {
                        // 403 = 서버가 자동 가입을 받지 않음, 429/503 = 잠시 뒤에. 나머지는 연결 문제.
                        LoggerInstance.Warning($"후원 서버 가입 실패, {wait}초 뒤 다시 시도합니다: {e.Message}");
                        if (e.Message.StartsWith("HTTP 403")) { _notices.Enqueue(("error", "이 후원 서버는 자동 가입을 받지 않습니다. 운영자에게 연결 토큰을 받아 주세요.")); _registering = false; return; }
                        try { await Task.Delay(TimeSpan.FromSeconds(wait), ct); } catch (OperationCanceledException) { return; }
                        wait = Math.Min(wait * 2, e.Message.StartsWith("HTTP 429") ? 3600 : 300);
                    }
                }
                _registering = false;
            }
            if (ct.IsCancellationRequested) return;
            _http.DefaultRequestHeaders.Remove("X-Agent-Token");
            _http.DefaultRequestHeaders.Add("X-Agent-Token", _config.AgentToken);
            LoggerInstance.Msg($"후원 서버 연결 시작: {_config.ServerUrl} (F9: SOOP 연동, F10 두 번: SOOP 연동 해제)");
            await PollLoop(ct);
        }

        // ── 직접 지급 (F7, GrantMenu.cs) ────────────────────────────────
        private GrantMenu _grantMenu;
        private GrantMenu CreateGrantMenu() => new GrantMenu(
            async () =>
            {
                using var doc = await Post("/api/agent/grants", new { game = GameId }, CancellationToken.None);
                var list = new System.Collections.Generic.List<GrantMenu.Item>();
                foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
                    list.Add(new GrantMenu.Item { Count = it.GetProperty("count").GetInt32(), Label = it.GetProperty("label").GetString() });
                bool approved = !doc.RootElement.TryGetProperty("approved", out var a) || a.ValueKind != JsonValueKind.False;
                return (approved, list);
            },
            async count =>
            {
                using var doc = await Post("/api/agent/grant", new { game = GameId, count }, CancellationToken.None);
                LoggerInstance.Msg($"직접 지급: 별풍선 {count}개");
                return null;
            });

        // 서버가 알려 주는 승인 상태. 바뀔 때만 화면에 알린다 (승인 완료 알림은 서버가 보낸다).
        private string _approval;
        private void WatchApproval(string approval)
        {
            if (approval == _approval) return;
            bool first = _approval == null;
            _approval = approval;
            if (approval == "pending" && first)
                _notices.Enqueue(("info", "후원 연동 승인 대기 중입니다. 운영자가 승인하면 후원이 게임에 반영됩니다."));
        }

        public override void OnDeinitializeMelon() { _cts?.Cancel(); StopLinkEdge(wait: false); }

        public override void OnGUI()
        {
            if (!_inGame) return;
            try { _effects?.Crates?.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"타이머 표시 오류: {e.Message}"); }
            try { _effects?.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"효과 타이머 표시 오류: {e.Message}"); }
            try { _roulette.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"룰렛 표시 오류: {e.Message}"); }
            try { _grantMenu.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"직접 지급 창 표시 오류: {e.Message}"); }
            try { PuzzleDebug.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"퍼즐 진단 그리기 오류: {e.Message}"); }
        }

        public override void OnLateUpdate()
        {
            if (!_inGame) return;
            try { _effects?.LateTick(); } catch (Exception e) { LoggerInstance.Warning($"만취 시야각 처리 오류: {e.Message}"); }
        }

        public override void OnUpdate()
        {
            if (_http == null) return;
            var kb = Keyboard.current;
            if (kb != null && kb.f9Key.wasPressedThisFrame) Task.Run(StartLink);
            if (kb != null && kb.f10Key.wasPressedThisFrame)
            {
                // 실수로 눌러도 해제되지 않게 5초 안에 한 번 더 눌러야 해제한다.
                if (Time.unscaledTime <= _unlinkConfirmUntil) { _unlinkConfirmUntil = 0f; Task.Run(RemoveLink); }
                else { _unlinkConfirmUntil = Time.unscaledTime + 5f; ShowNotice("SOOP 연동을 해제하려면 F10을 한 번 더 누르세요.", false); }
            }
            // F7: 직접 지급 창 (GrantMenu.cs). 게임 화면에서만, 연결 토큰을 받은 뒤에만.
            if (kb != null && kb.f7Key.wasPressedThisFrame)
            {
                if (!_inGame) { if (GrantMenu.IsOpen) _grantMenu.Close(); }
                else if (_registering || string.IsNullOrWhiteSpace(_config.AgentToken)) ShowNotice("후원 서버에 등록하는 중입니다. 잠시 뒤 다시 눌러 주세요.", false);
                else _grantMenu.Toggle();
            }
            if (!_inGame && GrantMenu.IsOpen) _grantMenu.Close();
            _grantMenu.Tick();
            if (_inGame) { try { PuzzleDebug.Tick(); } catch (Exception e) { LoggerInstance.Warning($"퍼즐 진단 오류: {e.Message}"); } }

            if (Time.unscaledTime >= _nextInGameCheck)
            {
                _nextInGameCheck = Time.unscaledTime + 1f;
                _inGame = Effects.InGame;
                // 지금 쓸 수 없는 효과를 1초마다 확인해 둔다 (폴링 때 서버에 보내서 룰렛에서 빼게 한다).
                if (_inGame) { try { _unavailable = Effects.Unavailable().ToArray(); } catch { _unavailable = Array.Empty<string>(); } }
                // 메뉴에서 기다리던 요청은 작업을 받지 않으므로 끊어도 잃는 것이 없다.
                if (_inGame && !_inflightAccept) _pollCts?.Cancel();
            }
            if (_inGame)
            {
                try { _effects.Tick(); }
                catch (Exception e) { LoggerInstance.Error($"효과 처리 오류: {e.Message}"); }
            }

            while (_notices.TryDequeue(out var n)) _messages.Post(n.message, n.kind == "error", n.kind == "donation" ? HideDonor(n.message) : null);
            // 감자 채팅: 서버가 모아 보낸 "감자" 채팅 수만큼 감자를 더한다.
            int chatPotatoes = Interlocked.Exchange(ref _chatPotatoes, 0);
            if (chatPotatoes > 0 && _inGame)
            {
                try { _effects.AddChatPotatoes(chatPotatoes); }
                catch (Exception e) { LoggerInstance.Warning($"감자 채팅 감자 추가 실패: {e.Message}"); }
            }
            _messages.Tick();
            // 룰렛이 멈추면 당첨 효과를 적용한다. 도는 동안에는 다음 후원을 꺼내지 않는다.
            // 단, 수호천사는 줄을 건너뛰어 바로 적용한다 (룰렛이 돌고 있어도, 앞에 후원이 밀려 있어도).
            if (_inGame) while (_jobs.TryDequeue(out var j)) _held.Add(j);
            for (int i = 0; _inGame && i < _held.Count; i++)
                if (IsGuardianJob(_held[i])) { var aj = _held[i]; _held.RemoveAt(i); i--; RunJob(aj, false); }
            if (_inGame && _roulette.Done) RunJob(_roulette.Take(), true);
            while (_inGame && !_roulette.Busy && _held.Count > 0)
            {
                var job = _held[0]; _held.RemoveAt(0);
                if (_roulette.TryStart(job))
                {
                    // 후원 문구 + "룰렛이 돌아갑니다!"를 먼저 띄우고, 효과는 룰렛이 멈춘 뒤 적용한다.
                    var lines = new System.Collections.Generic.List<string>();
                    if (job.TryGetProperty("headline", out var hl) && hl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(hl.GetString())) lines.Add(hl.GetString());
                    lines.Add($"{_roulette.Title}이 돌아갑니다!");
                    string text = string.Join("\n", lines);
                    _messages.Post(text, false, HideDonor(text));
                    break;
                }
                RunJob(job, false);
            }
        }

        private void RunJob(JsonElement job, bool fromRoulette)
        {
            string id = job.GetProperty("id").GetString();
            try
            {
                ApplyJob(job, fromRoulette);
                SendAck(id, "COMPLETED", null);
            }
            catch (NotAppliedException e)
            {
                // 효과를 쓸 수 없어서 아무것도 하지 않았다 (예: 고장낼 기계가 없음). 확인할 필요가 없으므로 실패로 끝낸다.
                LoggerInstance.Warning($"효과를 쓸 수 없어 건너뜀: {e.Message}");
                SendAck(id, "FAILED", e.Message);
            }
            catch (Exception e)
            {
                LoggerInstance.Error($"보상 적용 실패: {e}");
                // 효과 도중 예상 못 한 오류: 지급했는지 알 수 없으므로 자동 재시도하지 않고 확인 필요로 보고한다.
                SendAck(id, "REVIEW", e.Message);
            }
        }

        // ── 보상 ────────────────────────────────────────────────────────
        // reward 이름은 서버의 config/rules/potato-please.json 과 맞춰야 한다. 효과 목록은 Effects.cs.
        // 후원 문구(job.headline)와 효과 문구를 한 알림에 두 줄로 띄운다.
        //   예) "OO님이 별풍선 1개를 후원했습니다.\n눈이 내립니다"
        // fromRoulette: 후원 문구는 룰렛 시작 때 이미 띄웠으므로 "룰렛 당첨: OO"을 대신 넣는다.
        private void ApplyJob(JsonElement job, bool fromRoulette = false)
        {
            var lines = new System.Collections.Generic.List<string>();
            if (fromRoulette) lines.Add($"{_roulette.Title} 당첨: {_roulette.Winner}");
            else if (job.TryGetProperty("headline", out var h) && h.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(h.GetString()))
                lines.Add(h.GetString());
            Exception failure = null;
            int applied = 0;
            try
            {
                foreach (var r in job.GetProperty("rewards").EnumerateArray())
                {
                    string type = r.GetProperty("rewardType").GetString();
                    long amount = r.GetProperty("amount").GetInt64();
                    var p = r.TryGetProperty("params", out var pp) ? pp.Clone() : default;
                    lines.Add(_effects.Apply(type, amount, p));
                    applied++;
                    LoggerInstance.Msg($"보상 적용: {type} x{amount}");
                }
            }
            catch (Exception e) { failure = e; }
            // Effects는 효과를 쓸 수 없을 때 아무것도 바꾸기 전에 InvalidOperationException을 던진다.
            // 그 전에 적용된 효과가 하나도 없으면 "지급 안 함"이 확실하다.
            bool notApplied = failure is InvalidOperationException && applied == 0;
            // 효과가 실패해도 후원 문구는 보여 주고, 실패 이유를 한 줄 더 붙인다. 로그에는 후원자 닉네임을 빼고 남긴다.
            if (failure != null) lines.Add(notApplied ? $"(효과를 쓸 수 없음: {failure.Message})" : "(효과 적용 중 오류)");
            if (lines.Count > 0)
            {
                string text = string.Join("\n", lines);
                _messages.Post(text, failure != null, HideDonor(text));
            }
            if (failure != null) throw notApplied ? new NotAppliedException(failure.Message) : failure;
        }
        // 화면 알림은 모두 _messages(MessageFeed)를 거친다. 후원이 몰려도 알림이 길게 밀리지 않게 한다.
        private MessageFeed _messages;
        private void ShowNotice(string message, bool error) => _messages.Post(message, error);

        // 서버 후원 문구 "OO님이 별풍선 N개를 후원했습니다."에서 닉네임을 지운다 (로그 파일용).
        // 후원 종류 이름에는 "님이 "가 없으므로 마지막 "님이 " 앞까지가 닉네임이다.
        internal static string HideDonor(string text)
        {
            var lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                int at = lines[i].LastIndexOf("님이 ", StringComparison.Ordinal);
                if (at >= 0 && lines[i].EndsWith("후원했습니다.", StringComparison.Ordinal)) lines[i] = "(후원자)" + lines[i].Substring(at);
            }
            return string.Join("\n", lines);
        }

        // ── 서버 통신 (백그라운드 스레드) ────────────────────────────────
        // 롱 폴링: 서버가 요청을 붙잡고 있다가 후원이 들어오는 즉시 응답한다. 응답을 받으면 바로 다시 요청한다.
        // 메뉴 화면(acceptJobs=false)으로 기다리던 중 게임에 들어가면 그 요청을 끊고 acceptJobs=true로 다시 요청한다.
        private CancellationTokenSource _pollCts;
        private volatile bool _inflightAccept;
        private int _chatPotatoes; // 감자 채팅으로 받은, 아직 게임에 넣지 않은 감자 수
        private volatile string[] _unavailable = Array.Empty<string>(); // 지금 쓸 수 없는 효과 (예: 기계가 없어 machineBreak 불가)

        private async Task PollLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _pollCts = pollCts;
                try
                {
                    bool accept = _inGame;
                    _inflightAccept = accept;
                    using var doc = await Post("/api/agent/poll", new { game = GameId, acceptJobs = accept, wait = true, unavailable = _unavailable }, pollCts.Token);
                    var root = doc.RootElement;
                    foreach (var n in root.GetProperty("notices").EnumerateArray())
                        _notices.Enqueue((n.GetProperty("kind").GetString(), n.GetProperty("message").GetString()));
                    if (root.GetProperty("job").ValueKind == JsonValueKind.Object)
                        _jobs.Enqueue(root.GetProperty("job").Clone());
                    if (root.TryGetProperty("potatoChat", out var pc) && pc.TryGetInt32(out int pcn) && pcn > 0)
                        Interlocked.Add(ref _chatPotatoes, pcn);
                    // 감자 채팅 화면의 "감자 채팅 N / 최대 M". 감자 채팅이 끝나면 서버가 null을 준다.
                    if (root.TryGetProperty("potatoChatState", out var pcs) && pcs.ValueKind == JsonValueKind.Object)
                    {
                        Effects.ChatCount = pcs.TryGetProperty("chats", out var cc) && cc.TryGetInt32(out int ccn) ? ccn : 0;
                        Effects.ChatMax = pcs.TryGetProperty("max", out var cm) && cm.TryGetInt32(out int cmn) ? cmn : 0;
                    }
                    else if (root.TryGetProperty("potatoChatState", out _)) Effects.ChatCount = -1;
                    if (root.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.Object)
                        WatchLink(link.GetProperty("loggedIn").GetBoolean(), link.GetProperty("alive").GetBoolean(),
                                  link.TryGetProperty("seenAgo", out var sa) && sa.TryGetInt32(out int sec) ? sec : -1);
                    if (root.TryGetProperty("approval", out var ap) && ap.ValueKind == JsonValueKind.String) WatchApproval(ap.GetString());
                    bool rules = root.GetProperty("rulesLoaded").GetBoolean();
                    if (!rules && _status != "보상표 없음") LoggerInstance.Warning($"서버에 {GameId} 보상표(config/rules/{GameId}.json)가 없습니다.");
                    if (_status == "오류") LoggerInstance.Msg("후원 서버에 다시 연결했습니다.");
                    _status = rules ? "연결됨" : "보상표 없음";
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* 게임 진입으로 다시 요청 */ }
                catch (OperationCanceledException) { return; }
                catch (Exception e)
                {
                    // 토큰이 서버에 없음(삭제 등): 폴링을 멈추고 RunAgent가 토큰을 지우고 새로 가입한다.
                    if (e.Message.Contains("\"unknown_token\"")) { _tokenRevoked = true; return; }
                    // 운영자가 연결을 중지함: 다시 가입하지 않고 1분마다 확인한다 (재개되면 그대로 이어진다).
                    if (e.Message.Contains("\"disabled\""))
                    {
                        if (_status != "중지됨") { LoggerInstance.Warning("운영자가 이 연결을 중지했습니다."); _notices.Enqueue(("error", "후원 연동이 운영자에 의해 중지되었습니다. 운영자에게 문의하세요.")); }
                        _status = "중지됨";
                        try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { return; }
                        continue;
                    }
                    if (_status != "오류") LoggerInstance.Warning($"후원 서버 연결 실패: {e.Message}");
                    _status = "오류";
                    try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
                }
                finally { _pollCts = null; }
            }
        }

        // 지급 결과는 기다리지 않고 바로 보낸다. 실패하면 몇 번 다시 시도한다.
        private void SendAck(string jobId, string status, string message)
        {
            Task.Run(async () =>
            {
                for (int i = 0; i < 5; i++)
                {
                    try { using var _ = await Post("/api/agent/ack", new { jobId, status, message }, CancellationToken.None); return; }
                    catch (Exception e) { if (i == 4) LoggerInstance.Warning($"지급 결과 보고 실패: {e.Message}"); }
                    await Task.Delay(2000);
                }
            });
        }
        private async Task<JsonDocument> Post(string path, object body, CancellationToken ct)
        {
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await _http.PostAsync(_config.ServerUrl.TrimEnd('/') + path, content, ct);
            string text = await res.Content.ReadAsStringAsync();
            if (!res.IsSuccessStatusCode) throw new Exception($"HTTP {(int)res.StatusCode}: {text}");
            return JsonDocument.Parse(text);
        }

        // "HTTP 401: {"ok":false,"error":"..."}" 에서 error 문구만 꺼낸다 (게임 화면 알림용).
        internal static string ServerError(string m) { int i = m.IndexOf("\"error\":\"", StringComparison.Ordinal); if (i >= 0) { int s = i + 9, e = m.IndexOf('"', s); if (e > s) return m.Substring(s, e - s); } return m.Length > 120 ? m.Substring(0, 120) : m; }

        // F9: SOOP 로그인 창과 연결 페이지를 연다.
        private async Task StartLink()
        {
            if (_registering || string.IsNullOrWhiteSpace(_config.AgentToken))
            {
                _notices.Enqueue(("info", "후원 서버에 등록하는 중입니다. 잠시 뒤 F9를 다시 눌러 주세요."));
                return;
            }
            try
            {
                using var doc = await Post("/api/agent/link/start", new { }, CancellationToken.None);
                string login = doc.RootElement.GetProperty("loginUrl").GetString();
                string page = doc.RootElement.GetProperty("pageUrl").GetString();
                string key = doc.RootElement.GetProperty("sessionKey").GetString();
                Open(login);
                await Task.Delay(1500);
                // 연결 페이지는 화면 없는 Edge로 연다 (EdgeHeadless=false면 작은 창). 이 Edge가 켜져 있는 동안 후원을 받는다.
                string url = $"{page}#k={key}";
                StartLinkEdge(url);
                _config.LinkPageUrl = url; _config.Save();
                _notices.Enqueue(("info", "브라우저에서 SOOP 로그인을 완료하세요."));
            }
            catch (Exception e)
            {
                LoggerInstance.Error($"SOOP 연동 시작 실패: {e.Message}");
                _notices.Enqueue(("error", e.Message.Contains("\"unknown_token\"") ? "후원 연동 정보를 다시 받는 중입니다. 잠시 뒤 F9를 다시 눌러 주세요." : $"SOOP 연동 시작 실패: {ServerError(e.Message)}"));
            }
        }

        // F10(두 번): SOOP 연동 해제. 서버의 SOOP 토큰·아이디·닉네임을 지운다. 연결 창은 서버 응답을 보고 스스로 끊긴다.
        private float _unlinkConfirmUntil;
        private async Task RemoveLink()
        {
            try
            {
                using var _ = await Post("/api/agent/link/remove", new { }, CancellationToken.None);
                StopLinkEdge();
                _config.LinkPageUrl = null; _config.Save();
                _notices.Enqueue(("info", "SOOP 연동을 해제했습니다. 다시 연동하려면 F9를 누르세요."));
            }
            catch (Exception e)
            {
                LoggerInstance.Error($"SOOP 연동 해제 실패: {e.Message}");
                _notices.Enqueue(("error", $"SOOP 연동 해제 실패: {ServerError(e.Message)}"));
            }
        }

        // SOOP 로그인 창은 기본 브라우저로 연다 (로그인은 스트리머가 직접 해야 하므로 보여야 한다).
        private static void Open(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        // ── 연결 창 (숨은 Edge) ──────────────────────────────────────────
        // 이 모드 전용 저장 공간(UserData\PotatoDonationEdge)을 쓰는 Edge를 따로 띄운다. 평소 쓰는 Edge와 섞이지 않고,
        // 끌 때도 실행 명령에 이 저장 공간 경로가 들어 있는 msedge만 끈다.
        private Process _edge;
        private static string EdgeProfileDir => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PotatoDonationEdge");

        private static string FindEdge()
        {
            foreach (var baseDir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                if (string.IsNullOrEmpty(baseDir)) continue;
                string path = System.IO.Path.Combine(baseDir, "Microsoft", "Edge", "Application", "msedge.exe");
                if (System.IO.File.Exists(path)) return path;
            }
            return null;
        }

        // ── 연결 창 감시 ────────────────────────────────────────────────
        // 연결 창(숨은 Edge)이 꺼지거나 멈추면 채팅·후원이 게임에 오지 않는다. 서버가 알려 주는 상태를 보고 다시 띄운다.
        // - 게임을 켠 뒤 첫 응답에서 로그인은 돼 있는데 연결 창이 없으면 바로 띄운다 (F9 없이 자동 연결).
        // - 그 뒤로는 신호가 45초 넘게 없을 때 다시 띄운다. 너무 자주 띄우지 않게 1분에 한 번까지만.
        private bool _linkFirstCheck = true;
        private DateTime _linkDeadSince = DateTime.MinValue, _lastEdgeStart = DateTime.MinValue;

        private void WatchLink(bool loggedIn, bool alive, int seenAgo)
        {
            bool first = _linkFirstCheck; _linkFirstCheck = false;
            string url = _config.LinkPageUrl;
            // 연결 창(페이지)이 신호를 보내고 있으면 살아 있다. SOOP 채팅에 다시 연결하는 중(connecting/idle)이어도
            // 페이지가 스스로 다시 연결하므로 건드리지 않는다. 신호가 45초 넘게 없을 때만 다시 띄운다.
            bool pageAlive = seenAgo >= 0 && seenAgo < 45;
            if (string.IsNullOrEmpty(url) || !loggedIn || pageAlive) { _linkDeadSince = DateTime.MinValue; return; }
            var now = DateTime.UtcNow;
            if (_linkDeadSince == DateTime.MinValue) _linkDeadSince = now;
            bool due = first || (now - _linkDeadSince).TotalSeconds >= 10;
            if (!due || (now - _lastEdgeStart).TotalSeconds < 60) return;

            string why = first ? "게임 시작: 저장된 SOOP 연결로 자동 연결합니다"
                               : $"SOOP 연결 창 신호가 {(seenAgo >= 0 ? seenAgo + "초째" : "한 번도")} 없어 다시 띄웁니다";
            string exitInfo = "";
            try { if (_edge != null && _edge.HasExited) exitInfo = $" (이전 Edge 종료 코드 {_edge.ExitCode})"; } catch { }
            LoggerInstance.Warning(why + exitInfo);
            try { StartLinkEdge(url); _lastEdgeStart = DateTime.UtcNow; _linkDeadSince = DateTime.UtcNow; }
            catch (Exception e) { _lastEdgeStart = DateTime.UtcNow; LoggerInstance.Error($"SOOP 연결 창을 다시 띄우지 못했습니다: {e.Message}"); }
        }

        private void StartLinkEdge(string url)
        {
            StopLinkEdge();
            string exe = FindEdge();
            if (exe == null) throw new InvalidOperationException("Microsoft Edge를 찾지 못했습니다.");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            bool headless = _config.EdgeHeadless;
            if (headless) psi.ArgumentList.Add("--headless=new");
            psi.ArgumentList.Add($"--user-data-dir={EdgeProfileDir}");
            // 화면이 없어도 타이머·채팅 연결이 느려지지 않게 한다.
            foreach (var flag in new[] { "--no-first-run", "--no-default-browser-check", "--disable-extensions", "--mute-audio",
                                         "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows" })
                psi.ArgumentList.Add(flag);
            if (headless) psi.ArgumentList.Add(url);
            else { psi.ArgumentList.Add("--window-size=480,200"); psi.ArgumentList.Add($"--app={url}"); }
            _edge = Process.Start(psi);
            _lastEdgeStart = DateTime.UtcNow; _linkDeadSince = DateTime.MinValue;
            LoggerInstance.Msg($"SOOP 연결 창 시작 (PID {_edge?.Id}, {(headless ? "화면 없음" : "창 모드")})");
        }

        private void StopLinkEdge(bool wait = true)
        {
            try { if (_edge != null && !_edge.HasExited) _edge.Kill(entireProcessTree: true); } catch { }
            _edge = null;
            // Edge는 자기 자신을 다시 띄우기도 해서 PID만으로는 남을 수 있다. 전용 저장 공간을 쓰는 msedge를 모두 끈다.
            try
            {
                string dir = EdgeProfileDir.Replace("'", "''");
                string ps = "$p='" + dir + "'; Get-CimInstance Win32_Process -Filter \"Name='msedge.exe'\" | " +
                            "Where-Object { $_.CommandLine -and $_.CommandLine.Contains($p) } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }";
                var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(ps)) })
                    psi.ArgumentList.Add(a);
                var killer = Process.Start(psi); if (wait) killer?.WaitForExit(10000);
            }
            catch (Exception e) { LoggerInstance.Warning($"이전 연결 창 정리 실패: {e.Message}"); }
        }
    }

    // 효과를 쓸 수 없어 아무것도 하지 않았음을 뜻한다. 서버에 FAILED(지급 안 함)로 보고한다.
    public class NotAppliedException : Exception { public NotAppliedException(string m) : base(m) { } }

    public class Config
    {
        public string ServerUrl { get; set; } = "https://potatopleasesoop.kro.kr";
        public string AgentToken { get; set; } = "";
        // true(기본): SOOP 연결 창을 화면 없이 띄운다. 연결 문제를 볼 때만 false로 바꾸면 작은 창으로 뜬다.
        public bool EdgeHeadless { get; set; } = true;
        // 마지막으로 연동한 SOOP 연결 페이지 주소(세션 키 포함). F9로 연동하면 저장되고, 게임을 다시 켜면 이 주소로 자동 연결한다.
        // 이 PC에만 저장된다. F10 두 번(연동 해제)으로 지워진다.
        public string LinkPageUrl { get; set; }
        // 채소 상자 대신 거대감자가 나올 확률 (0.0 ~ 1.0, 기본 0.0)
        public float BossPotatoChance { get; set; } = 0.0f;
        // 거대감자 크기 배수 (기본 1.0 = 원래 크기)
        public float BossPotatoScale { get; set; } = 1.0f;
        // 거대감자/채소 상자 실패 시 감자 증가 % (기본 10)
        public float CrateFailPercent { get; set; } = 10.0f;
        // 감자 증가·감소 효과 한 번에 바뀌는 감자 수 상한 (퍼센트로 계산해도 이 이상은 안 바뀐다). 기본 500.
        public int MaxPotatoesPerEvent { get; set; } = 500;
        // 정전 그림 퍼즐에 UserData\PotatoDonationPuzzle 폴더의 사진을 쓸지 (기본 true). 사진 때문에 문제가 생기면 false로 바꾸면 내장 그림만 쓴다.
        public bool PuzzlePhotos { get; set; } = true;

        private static string FilePath => System.IO.Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PotatoDonation.json");
        // 임시 파일에 다 쓴 뒤 바꿔치기한다. 저장 도중 PC가 꺼져도 설정 파일(토큰)이 반쯤 쓰인 채로 남지 않는다.
        public void Save()
        {
            string tmp = FilePath + ".tmp";
            System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            if (System.IO.File.Exists(FilePath)) System.IO.File.Replace(tmp, FilePath, null); else System.IO.File.Move(tmp, FilePath);
        }

        public static Config LoadOrCreate(MelonLogger.Instance log)
        {
            string path = FilePath;
            if (!System.IO.File.Exists(path))
            {
                System.IO.File.WriteAllText(path, JsonSerializer.Serialize(new Config(), new JsonSerializerOptions { WriteIndented = true }));
                log.Msg($"설정 파일을 만들었습니다: {path}");
            }
            try { return JsonSerializer.Deserialize<Config>(System.IO.File.ReadAllText(path)) ?? new Config(); }
            catch (Exception e)
            {
                // 파일이 깨졌으면(저장 중 PC가 꺼짐 등) 백업해 두고 기본값으로 새로 만든다. 토큰이 없으니 게임이 서버에 다시 가입한다.
                string broken = path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try { System.IO.File.Move(path, broken); } catch { }
                log.Warning($"설정 파일이 손상되어 새로 만듭니다 (이전 파일: {System.IO.Path.GetFileName(broken)}): {e.Message}");
                var fresh = new Config();
                try { System.IO.File.WriteAllText(path, JsonSerializer.Serialize(fresh, new JsonSerializerOptions { WriteIndented = true })); } catch { }
                return fresh;
            }
        }
    }
}

// net6 참조 구성에서 컴파일러가 이 특성을 찾지 못해 직접 정의한다.
namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.All, AllowMultiple = false, Inherited = false)]
    internal sealed class NullableAttribute : Attribute { public NullableAttribute(byte b) { } public NullableAttribute(byte[] b) { } }
    [AttributeUsage(AttributeTargets.All, AllowMultiple = false, Inherited = false)]
    internal sealed class NullableContextAttribute : Attribute { public NullableContextAttribute(byte b) { } }
}













