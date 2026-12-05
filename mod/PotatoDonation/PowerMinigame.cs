using System;
using System.Collections.Generic;
using System.Text.Json;
using HarmonyLib;
using Il2CppPotatoPeeler;
using UnityEngine;
using UnityEngine.InputSystem;
using Random = UnityEngine.Random;

namespace PotatoDonation
{
    // ── 정전 수리 미니게임 ──────────────────────────────────────────────
    // 후원 정전(powerOut) 중에는 메인 차단기가 잠긴다 (Locked).
    // 플레이어가 차단기를 올리려 하면(PowerSwitch.Toggle/Set) 아래 패치가 막고 미니게임을 연다.
    // 정전마다 params.games 중 하나를 무작위로 고른다:
    //   timing = 좌우로 움직이는 바늘이 초록 칸에 있을 때 스페이스바. stages번 연속 성공. 마지막 단계는 최종 점검 (bossZone, bossSpeed).
    //   slide  = 슬라이딩 그림 퍼즐 (slideSize x slideSize). 방향키/WASD로 빈칸 옆 조각을 민다. 그림을 맞추면 성공.
    //   quiz   = 상식 퀴즈. 방향키/WS로 고르고 스페이스바/엔터로 답한다. quizCount문제 연속 정답. 문제는 서버가 params.quiz로 보낸다.
    // 미니게임 창이 열려 있는 동안 플레이어는 움직이지 않는다 (Effects.Tick).
    // ESC / E / Backspace를 누르면 미니게임을 그만두고 움직일 수 있다. 진행도(단계, 퍼즐 배치, 퀴즈)는 남아서
    // 정전 시간 안에 차단기를 다시 올리려 하면 하던 미니게임을 이어서 한다.
    public class PowerMinigame
    {
        public enum Mode { Timing, Slide, Quiz }

        public static bool Locked { get; private set; }
        private static PowerMinigame _current;

        public Mode Kind { get; private set; }
        public bool IsOpen => Locked && _open;
        public bool SawOff; // 정전이 실제로 걸린 걸 확인했다
        private Action _onWin;
        private bool _open;
        private Vector3 _at;
        private float _lockUntil, _flashUntil, _openedAt, _reopenAfter;
        private bool _flashGood;
        private string _flashText;
        private GUIStyle _title, _hint, _big, _tileNum, _quizQ, _quizC;

        // 공통
        public int Stages { get; private set; }
        private int _done;
        private bool _missReset = true;
        private float _missLock = 1f;

        // timing
        private float _zoneStartW = 0.12f, _zoneEndW = 0.08f, _speedStart = 1.4f, _speedEnd = 2.1f, _bossZone = 0.06f, _bossSpeed = 2.45f;
        private float _needle, _dir = 1f, _zoneStart, _zoneWidth;

        // slide
        private int _size = 3, _shuffle = 80, _moves;
        private int[] _board;

        // quiz
        private readonly List<(string q, string[] choices, int answer)> _quiz = new List<(string, string[], int)>();
        private int _quizAt, _pick;
        private string[] _shown; private int _shownAnswer;
        private float _quizMissLock = 3f;

        private static double P(JsonElement p, string name, double fallback) =>
            p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.TryGetDouble(out var d) ? d : fallback;

        public void Arm(JsonElement p, Action onWin)
        {
            Locked = true; _current = this;
            _onWin = onWin; _open = false; SawOff = false; _done = 0;
            Stages = Mathf.Clamp((int)P(p, "stages", 4), 1, 10);
            _missReset = !(p.ValueKind == JsonValueKind.Object && p.TryGetProperty("missReset", out var mr) && mr.ValueKind == JsonValueKind.False);
            _missLock = Mathf.Clamp((float)P(p, "missLock", 1.0), 0f, 5f);
            _zoneStartW = Mathf.Clamp((float)P(p, "zoneStart", 0.12), 0.01f, 0.5f);
            _zoneEndW = Mathf.Clamp((float)P(p, "zoneEnd", 0.08), 0.01f, 0.5f);
            _bossZone = Mathf.Clamp((float)P(p, "bossZone", 0.06), 0.01f, 0.5f);
            _bossSpeed = Mathf.Clamp((float)P(p, "bossSpeed", 2.45), 0.1f, 6f);
            _speedStart = Mathf.Clamp((float)P(p, "speedStart", 1.4), 0.1f, 6f);
            _speedEnd = Mathf.Clamp((float)P(p, "speedEnd", 2.1), 0.1f, 6f);
            _size = Mathf.Clamp((int)P(p, "slideSize", 3), 2, 5);
            _shuffle = Mathf.Clamp((int)P(p, "slideShuffle", 80), 10, 1000);
            _quizMissLock = Mathf.Clamp((float)P(p, "quizMissLock", 3.0), 0f, 10f);

            _quiz.Clear();
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("quiz", out var qs) && qs.ValueKind == JsonValueKind.Array)
                foreach (var q in qs.EnumerateArray())
                {
                    try
                    {
                        var ch = new List<string>();
                        foreach (var c in q.GetProperty("choices").EnumerateArray()) ch.Add(c.GetString());
                        int ans = q.GetProperty("answer").GetInt32();
                        if (ch.Count >= 2 && ans >= 0 && ans < ch.Count) _quiz.Add((q.GetProperty("q").GetString(), ch.ToArray(), ans));
                    }
                    catch { }
                }

            // 어떤 미니게임을 쓸지 고른다.
            var pool = new List<Mode>();
            if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("games", out var gs) && gs.ValueKind == JsonValueKind.Array)
                foreach (var g in gs.EnumerateArray())
                    switch (g.GetString())
                    {
                        case "timing": pool.Add(Mode.Timing); break;
                        case "slide": pool.Add(Mode.Slide); break;
                        case "quiz": if (_quiz.Count > 0) pool.Add(Mode.Quiz); break;
                    }
            if (pool.Count == 0) { pool.Add(Mode.Timing); pool.Add(Mode.Slide); if (_quiz.Count > 0) pool.Add(Mode.Quiz); }
            Kind = pool[Random.Range(0, pool.Count)];
            if (Kind == Mode.Quiz) Stages = Mathf.Clamp((int)P(p, "quizCount", 3), 1, _quiz.Count);

            if (Kind == Mode.Slide) NewBoard();
            if (Kind == Mode.Quiz) { _quizAt = 0; ShowQuestion(); }
        }

        // 정전 중에 정전이 또 왔다.
        public void AddStages(int n)
        {
            if (Kind == Mode.Slide) { NewBoard(); return; }        // 퍼즐은 다시 섞는다
            if (Kind == Mode.Quiz) { Stages = Math.Min(_quiz.Count, Stages + 1); return; }
            Stages = Math.Min(20, Stages + 1); // 스페이스바 미니게임도 1단계씩만 늘린다
        }
        public string ExtendText => Kind == Mode.Slide ? "퍼즐이 다시 섞였습니다" : Kind == Mode.Quiz ? $"퀴즈 {Stages}문제를 맞혀야 합니다" : $"차단기를 {Stages}번 고쳐야 합니다";

        public void Disarm() { Locked = false; _open = false; }

        // 미니게임 창만 닫는다 (정전과 진행도는 그대로). 그만두려고 누른 E가 차단기를 다시 건드려 바로 열리지 않게 잠깐 막는다.
        private void Close() { _open = false; _reopenAfter = Time.unscaledTime + 0.6f; }

        // 패치에서 부른다: 잠긴 차단기를 올리려 했다.
        internal static void RequestOpen(PowerSwitch sw)
        {
            var g = _current;
            if (g == null || !Locked) return;
            g._at = sw != null ? sw.transform.position : (Effects.Player?.Transform.position ?? Vector3.zero);
            if (g._open || Time.unscaledTime < g._reopenAfter) return;
            // 플레이어가 차단기 근처에 있을 때만 연다. 게임이 스스로 전원을 올리려 할 때(눈보라 복구 등)는 조용히 막기만 한다.
            var pl = Effects.Player;
            if (sw != null && pl != null && Vector3.Distance(pl.Transform.position, sw.transform.position) > 6f) return;
            g._open = true;
            g._openedAt = Time.unscaledTime;
            g._lockUntil = Math.Max(g._lockUntil, Time.unscaledTime + 0.25f); // 차단기를 누른 키가 바로 입력되지 않게
            if (g.Kind == Mode.Timing) { g._needle = 0f; g._dir = 1f; g.NewZone(); }
        }

        private void Win()
        {
            var win = _onWin;
            Disarm();
            win?.Invoke();
        }

        private void Flash(bool good, string text) { _flashGood = good; _flashText = text; _flashUntil = Time.unscaledTime + (good ? 0.4f : 0.8f); }

        public void Tick(Player player)
        {
            PuzzlePhotos.Tick(); // 바꿔치기한 이전 사진 텍스처를 게임 프레임에서 지운다
            if (!_open) return;
            if (!Locked) { _open = false; return; }
            if (player != null && Vector3.Distance(player.Transform.position, _at) > 8f) { Close(); return; }
            var kb = Keyboard.current;
            if (kb == null) return;
            // 그만두기. 차단기를 연 E 입력이 바로 닫지 않게 열고 0.3초 뒤부터 받는다.
            if (Time.unscaledTime - _openedAt > 0.3f && (kb.escapeKey.wasPressedThisFrame || kb.eKey.wasPressedThisFrame || kb.backspaceKey.wasPressedThisFrame)) { Close(); return; }
            bool ready = Time.unscaledTime >= _lockUntil;
            switch (Kind)
            {
                case Mode.Timing: TickTiming(kb, ready); break;
                case Mode.Slide: if (ready) TickSlide(kb); break;
                case Mode.Quiz: if (ready) TickQuiz(kb); break;
            }
        }

        // ── timing ──
        // 마지막 단계 = 최종 점검. 그 전 단계들은 zoneStart→zoneEnd, speedStart→speedEnd로 조금씩 어려워진다.
        private bool IsBoss => Kind == Mode.Timing && Stages >= 2 && _done == Stages - 1;
        private float Progress => Stages <= 2 ? 0f : Mathf.Clamp01(_done / (float)(Stages - 2));
        private float ZoneNow => IsBoss ? _bossZone : Mathf.Lerp(_zoneStartW, _zoneEndW, Progress);
        private float SpeedNow => IsBoss ? _bossSpeed : Mathf.Lerp(_speedStart, _speedEnd, Progress);

        private void NewZone()
        {
            _zoneWidth = ZoneNow;
            _zoneStart = Random.Range(0.05f, 0.95f - _zoneWidth);
        }

        private void TickTiming(Keyboard kb, bool ready)
        {
            float speed = SpeedNow; // 막대 폭/초
            _needle += _dir * speed * Time.unscaledDeltaTime;
            if (_needle > 1f) { _needle = 2f - _needle; _dir = -1f; }
            if (_needle < 0f) { _needle = -_needle; _dir = 1f; }
            if (!ready || !kb.spaceKey.wasPressedThisFrame) return;
            bool hit = _needle >= _zoneStart && _needle <= _zoneStart + _zoneWidth;
            if (hit)
            {
                _done++;
                if (_done >= Stages) { Win(); return; }
                Flash(true, IsBoss ? "최종 점검 시작!" : "성공!");
                if (IsBoss) _flashUntil = Time.unscaledTime + 1.0f;
            }
            else
            {
                bool wasBoss = IsBoss;
                _done = _missReset ? 0 : Math.Max(0, _done - 1);
                _lockUntil = Time.unscaledTime + _missLock;
                Flash(false, wasBoss ? "점검 실패! 처음부터" : _missReset ? "지지직! 처음부터" : "지지직! 실패");
            }
            NewZone();
        }

        // ── slide ──
        // _board[i] = 그 자리에 있는 조각 번호 (0..n*n-2), 빈칸은 n*n-1. 맞으면 _board[i] == i.
        private void NewBoard()
        {
            int n = _size, cells = n * n;
            _board = new int[cells];
            for (int i = 0; i < cells; i++) _board[i] = i;
            int empty = cells - 1, last = -1;
            // 빈칸을 무작위로 움직여 섞는다 (항상 풀 수 있는 배치).
            for (int k = 0; k < _shuffle || Solved(); k++)
            {
                var opts = new List<int>();
                int r = empty / n, c = empty % n;
                if (r > 0) opts.Add(empty - n);
                if (r < n - 1) opts.Add(empty + n);
                if (c > 0) opts.Add(empty - 1);
                if (c < n - 1) opts.Add(empty + 1);
                opts.Remove(last); // 바로 되돌리지 않는다
                int to = opts[Random.Range(0, opts.Count)];
                (_board[empty], _board[to]) = (_board[to], _board[empty]);
                last = empty; empty = to;
                if (k > 5000) break;
            }
            _moves = 0;
            _photo = PuzzlePhotos.PickAndLoad(); // 사진이 있으면 사진, 없으면 내장 그림
            _pic = PickPicture();
        }

        private bool Solved()
        {
            for (int i = 0; i < _board.Length; i++) if (_board[i] != i) return false;
            return true;
        }

        private void TickSlide(Keyboard kb)
        {
            int n = _size, empty = Array.IndexOf(_board, n * n - 1), r = empty / n, c = empty % n, to = -1;
            // 누른 방향으로 조각이 움직인다 (빈칸은 반대로).
            if ((kb.upArrowKey.wasPressedThisFrame || kb.wKey.wasPressedThisFrame) && r < n - 1) to = empty + n;
            else if ((kb.downArrowKey.wasPressedThisFrame || kb.sKey.wasPressedThisFrame) && r > 0) to = empty - n;
            else if ((kb.leftArrowKey.wasPressedThisFrame || kb.aKey.wasPressedThisFrame) && c < n - 1) to = empty + 1;
            else if ((kb.rightArrowKey.wasPressedThisFrame || kb.dKey.wasPressedThisFrame) && c > 0) to = empty - 1;
            if (to < 0) return;
            (_board[empty], _board[to]) = (_board[to], _board[empty]);
            _moves++;
            if (Solved()) Win();
        }

        // 퍼즐 그림 10장. 정전마다 하나를 무작위로 고른다 (바로 전 그림은 피한다).
        // 직접 만든 Texture2D를 GUI에 그리면 IL2CPP에서 네이티브 핸들이 깨져 게임이 꺼진 적이 있어서(AccessViolation),
        // 텍스처를 만들지 않고 색 배열(res x res, 아래가 0행)을 Texture2D.whiteTexture에 색을 입혀 칸마다 그린다.
        public static readonly string[] PictureNames = { "웃는 감자", "눈사람", "강아지", "우리 집", "무지개", "돛단배", "달밤의 산", "꽃밭", "수박", "모닥불" };
        private static readonly Dictionary<int, Color[]> _pictures = new Dictionary<int, Color[]>();
        private static int _lastPic = -1;
        private int _pic;
        private string _photo; // 사진 퍼즐이면 사진 파일 경로 (PuzzlePhotos), 내장 그림이면 null

        private static int PickPicture()
        {
            int i = Random.Range(0, PictureNames.Length);
            if (i == _lastPic) i = (i + 1 + Random.Range(0, PictureNames.Length - 1)) % PictureNames.Length;
            _lastPic = i;
            return i;
        }

        private static Color[] Picture(int pic, int res)
        {
            int key = pic * 1000 + res;
            if (_pictures.TryGetValue(key, out var hit)) return hit;
            var px = new Color[res * res];
            for (int y = 0; y < res; y++)
                for (int x = 0; x < res; x++)
                {
                    var c = ColorAt(pic, (x + 0.5f) / res, (y + 0.5f) / res, 1f / res);
                    c.a = 1f;
                    px[y * res + x] = c;
                }
            _pictures[key] = px;
            return px;
        }

        // ── 그림 도우미 (u = 오른쪽, v = 위, 0~1) ──
        private static bool Circle(Vector2 p, float cx, float cy, float r) => (p - new Vector2(cx, cy)).sqrMagnitude < r * r;
        private static bool Ellipse(Vector2 p, float cx, float cy, float rx, float ry) { float a = (p.x - cx) / rx, b = (p.y - cy) / ry; return a * a + b * b < 1f; }
        private static bool Box(Vector2 p, float x0, float y0, float x1, float y1) => p.x >= x0 && p.x <= x1 && p.y >= y0 && p.y <= y1;
        private static bool Tri(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = (p.x - b.x) * (a.y - b.y) - (a.x - b.x) * (p.y - b.y);
            float d2 = (p.x - c.x) * (b.y - c.y) - (b.x - c.x) * (p.y - c.y);
            float d3 = (p.x - a.x) * (c.y - a.y) - (c.x - a.x) * (p.y - a.y);
            bool neg = d1 < 0 || d2 < 0 || d3 < 0, pos = d1 > 0 || d2 > 0 || d3 > 0;
            return !(neg && pos);
        }
        private static bool Line(Vector2 p, float ax, float ay, float bx, float by, float w)
        {
            var a = new Vector2(ax, ay); var ab = new Vector2(bx, by) - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return (p - (a + ab * t)).magnitude < w;
        }
        private static float Hash(int x, int y) { float h = Mathf.Sin(x * 127.1f + y * 311.7f) * 43758.547f; return h - Mathf.Floor(h); }
        // 하늘의 별 (격자마다 일부 칸에 작은 점)
        private static bool Star(Vector2 p, float px, int grid = 12)
        {
            int cx = (int)(p.x * grid), cy = (int)(p.y * grid);
            if (Hash(cx, cy) < 0.72f) return false;
            var c = new Vector2((cx + 0.2f + 0.6f * Hash(cx + 7, cy)) / grid, (cy + 0.2f + 0.6f * Hash(cx, cy + 3)) / grid);
            return (p - c).magnitude < Mathf.Max(0.008f, px * 0.55f);
        }
        private static Color Hex(int rgb) => new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f);

        private static Color ColorAt(int pic, float u, float v, float px)
        {
            var p = new Vector2(u, v);
            float dot = Mathf.Max(0.014f, px * 0.6f); // 눈동자 같은 작은 점이 사라지지 않는 크기
            Color col;
            switch (pic)
            {
                default: // 0. 웃는 감자
                {
                    col = v < 0.28f ? Color.Lerp(Hex(0x337322), Hex(0x4da640), v / 0.28f) : Color.Lerp(Hex(0xd9ebff), Hex(0x5999f2), (v - 0.28f) / 0.72f);
                    if (v < 0.28f && ((int)(u * 8f) + (int)(v * 8f)) % 2 == 0) col *= 0.9f;
                    if (Circle(p, 0.82f, 0.84f, 0.1f)) col = Hex(0xffd126);
                    if (Circle(p, 0.2f, 0.8f, 0.07f) || Circle(p, 0.29f, 0.84f, 0.08f) || Circle(p, 0.38f, 0.8f, 0.06f)) col = Color.white;
                    float ex = (u - 0.48f) / 0.32f, ey = (v - 0.45f) / 0.27f, e = ex * ex + ey * ey;
                    if (e < 1.15f) col = Hex(0x5a3d1c);
                    if (e < 1f)
                    {
                        col = Color.Lerp(Hex(0xd19e57), Hex(0x8c612e), Mathf.Clamp01(e * 0.5f + (0.45f - v) * 0.9f));
                        if (Circle(p, 0.39f, 0.52f, Mathf.Max(0.05f, px * 1.2f)) || Circle(p, 0.57f, 0.52f, Mathf.Max(0.05f, px * 1.2f))) col = Color.white;
                        if (Circle(p, 0.39f, 0.52f, dot * 1.6f) || Circle(p, 0.57f, 0.52f, dot * 1.6f)) col = Color.black;
                        float mx = (u - 0.48f) / 0.1f;
                        if (Mathf.Abs(mx) < 1f && Mathf.Abs(v - 0.4f + 0.04f * (1f - mx * mx)) < Mathf.Max(0.012f, px * 0.6f)) col = Hex(0x731a1a);
                        if (Circle(p, 0.32f, 0.42f, 0.04f) || Circle(p, 0.64f, 0.42f, 0.04f)) col = Color.Lerp(col, Hex(0xff8080), 0.45f);
                    }
                    break;
                }
                case 1: // 눈사람
                {
                    col = Color.Lerp(Hex(0x0d1a4d), Hex(0x33518c), 1f - v);
                    if (Star(p, px, 10)) col = Color.white;
                    if (v < 0.2f + 0.03f * Mathf.Sin(u * 9f)) col = Color.Lerp(Hex(0xc8d4ea), Hex(0xf2f6ff), v / 0.23f);
                    if (Line(p, 0.39f, 0.5f, 0.24f, 0.62f, 0.012f) || Line(p, 0.61f, 0.5f, 0.76f, 0.62f, 0.012f)) col = Hex(0x6b4423);
                    if (Circle(p, 0.5f, 0.25f, 0.17f) || Circle(p, 0.5f, 0.49f, 0.12f) || Circle(p, 0.5f, 0.69f, 0.09f)) col = Color.Lerp(Color.white, Hex(0xc8d4ea), Mathf.Clamp01((0.5f - u) * 2f + 0.2f));
                    if (Box(p, 0.4f, 0.585f, 0.6f, 0.625f)) col = Hex(0xd42a2a);
                    if (Box(p, 0.53f, 0.52f, 0.57f, 0.6f)) col = Hex(0xd42a2a);
                    if (Circle(p, 0.46f, 0.715f, dot) || Circle(p, 0.54f, 0.715f, dot)) col = Color.black;
                    if (Tri(p, new Vector2(0.5f, 0.705f), new Vector2(0.5f, 0.675f), new Vector2(0.6f, 0.685f))) col = Hex(0xff8c1a);
                    if (Circle(p, 0.5f, 0.5f, dot) || Circle(p, 0.5f, 0.44f, dot) || Circle(p, 0.5f, 0.3f, dot)) col = Hex(0x222222);
                    if (Box(p, 0.4f, 0.76f, 0.6f, 0.785f) || Box(p, 0.44f, 0.785f, 0.56f, 0.9f)) col = Hex(0x1a1a1a);
                    if (Box(p, 0.44f, 0.785f, 0.56f, 0.81f)) col = Hex(0x2e7d32);
                    break;
                }
                case 2: // 강아지
                {
                    col = Color.Lerp(Hex(0xfff1c9), Hex(0xffc9d9), v);
                    if (((int)(u * 10f) + (int)(v * 10f)) % 2 == 0) col *= 0.97f;
                    if (Ellipse(p, 0.22f, 0.55f, 0.1f, 0.22f) || Ellipse(p, 0.78f, 0.55f, 0.1f, 0.22f)) col = Hex(0x6b3e1e);
                    if (Ellipse(p, 0.5f, 0.48f, 0.3f, 0.29f)) col = Hex(0xd9a066);
                    if (Ellipse(p, 0.62f, 0.6f, 0.1f, 0.09f)) col = Hex(0xb87a42); // 눈가 얼룩
                    if (Ellipse(p, 0.5f, 0.36f, 0.15f, 0.11f)) col = Hex(0xfbe6c8);
                    if (Circle(p, 0.39f, 0.57f, 0.04f) || Circle(p, 0.61f, 0.57f, 0.04f)) col = Hex(0x1a1a1a);
                    if (Circle(p, 0.4f, 0.585f, dot * 0.7f) || Circle(p, 0.62f, 0.585f, dot * 0.7f)) col = Color.white;
                    if (Ellipse(p, 0.5f, 0.43f, 0.055f, 0.038f)) col = Hex(0x1a1a1a);
                    if (Line(p, 0.5f, 0.41f, 0.5f, 0.35f, 0.008f) || Line(p, 0.44f, 0.33f, 0.5f, 0.35f, 0.008f) || Line(p, 0.56f, 0.33f, 0.5f, 0.35f, 0.008f)) col = Hex(0x5a3a22);
                    if (Ellipse(p, 0.5f, 0.28f, 0.04f, 0.055f) && v < 0.33f) col = Hex(0xff6f8a);
                    if (Box(p, 0.28f, 0.13f, 0.72f, 0.18f) && !Ellipse(p, 0.5f, 0.48f, 0.3f, 0.29f)) col = Hex(0xd42a2a);
                    if (Circle(p, 0.5f, 0.12f, 0.035f)) col = Hex(0xffd126);
                    break;
                }
                case 3: // 우리 집
                {
                    col = Color.Lerp(Hex(0xcfe8ff), Hex(0x4f95e8), v);
                    if (Circle(p, 0.14f, 0.86f, 0.08f)) col = Hex(0xffd126);
                    if (Circle(p, 0.5f, 0.88f, 0.05f) || Circle(p, 0.56f, 0.9f, 0.06f) || Circle(p, 0.62f, 0.88f, 0.045f)) col = Color.white;
                    if (v < 0.25f) col = Color.Lerp(Hex(0x2f7a2a), Hex(0x5cb84a), v / 0.25f);
                    if (Tri(p, new Vector2(0.45f, 0.2f), new Vector2(0.38f, 0f), new Vector2(0.62f, 0f)) || Tri(p, new Vector2(0.45f, 0.2f), new Vector2(0.55f, 0.2f), new Vector2(0.62f, 0f))) col = Hex(0xd8c39a);
                    if (Box(p, 0.62f, 0.56f, 0.67f, 0.72f)) col = Hex(0x8a3324);
                    if (Box(p, 0.3f, 0.2f, 0.7f, 0.5f)) col = Hex(0xf3e2a9);
                    if (Tri(p, new Vector2(0.24f, 0.5f), new Vector2(0.76f, 0.5f), new Vector2(0.5f, 0.72f))) col = Hex(0xc0392b);
                    if (Box(p, 0.45f, 0.2f, 0.55f, 0.37f)) col = Hex(0x7b4a24);
                    if (Circle(p, 0.53f, 0.28f, dot * 0.8f)) col = Hex(0xffd126);
                    if (Box(p, 0.34f, 0.35f, 0.42f, 0.45f) || Box(p, 0.58f, 0.35f, 0.66f, 0.45f))
                    {
                        col = Hex(0x9fd3ff);
                        if (Mathf.Abs(u - 0.38f) < 0.006f || Mathf.Abs(u - 0.62f) < 0.006f || Mathf.Abs(v - 0.4f) < 0.006f) col = Color.white;
                    }
                    if (Box(p, 0.8f, 0.2f, 0.84f, 0.36f)) col = Hex(0x6b4423);
                    if (Circle(p, 0.82f, 0.43f, 0.1f)) col = Hex(0x2e8b3a);
                    if (Circle(p, 0.79f, 0.46f, dot) || Circle(p, 0.86f, 0.41f, dot)) col = Hex(0xe53935); // 사과
                    break;
                }
                case 4: // 무지개
                {
                    col = Color.Lerp(Hex(0xe6f4ff), Hex(0x6fb4f5), v);
                    if (Circle(p, 0.86f, 0.86f, 0.07f)) col = Hex(0xffe14d);
                    float r = (p - new Vector2(0.5f, 0.12f)).magnitude;
                    if (r > 0.28f && r < 0.5f && v > 0.12f)
                    {
                        var bands = new[] { 0x7b3fe4, 0x3f51e4, 0x29a3e0, 0x3cba54, 0xf4d03f, 0xf39c12, 0xe53935 };
                        int bi = Mathf.Clamp((int)((r - 0.28f) / 0.22f * 7f), 0, 6);
                        col = Hex(bands[bi]);
                    }
                    if (v < 0.13f + 0.05f * Mathf.Sin(u * 6f + 1f)) col = Color.Lerp(Hex(0x3a8f2f), Hex(0x6cc456), v / 0.18f);
                    if (Circle(p, 0.12f, 0.18f, 0.08f) || Circle(p, 0.2f, 0.16f, 0.07f) || Circle(p, 0.05f, 0.15f, 0.06f)
                        || Circle(p, 0.88f, 0.18f, 0.08f) || Circle(p, 0.8f, 0.16f, 0.07f) || Circle(p, 0.95f, 0.15f, 0.06f)) col = Color.white;
                    if (Line(p, 0.3f, 0.82f, 0.33f, 0.8f, 0.007f) || Line(p, 0.33f, 0.8f, 0.36f, 0.82f, 0.007f)
                        || Line(p, 0.42f, 0.88f, 0.45f, 0.86f, 0.007f) || Line(p, 0.45f, 0.86f, 0.48f, 0.88f, 0.007f)) col = Hex(0x333333);
                    break;
                }
                case 5: // 돛단배
                {
                    col = v > 0.4f ? Color.Lerp(Hex(0xffd27a), Hex(0xff7a59), (v - 0.4f) / 0.6f) : Color.Lerp(Hex(0x0b4f8a), Hex(0x2a86c9), v / 0.4f);
                    if (v > 0.4f && Circle(p, 0.5f, 0.4f, 0.13f)) col = Hex(0xfff0a0);
                    if (v < 0.4f && Mathf.Sin(u * 40f + Mathf.Floor(v * 20f) * 1.7f) > 0.85f && ((int)(v * 20f)) % 2 == 0) col = Color.Lerp(col, Color.white, 0.5f);
                    if (v < 0.4f && v > 0.33f && Mathf.Abs(u - 0.5f) < 0.13f) col = Color.Lerp(col, Hex(0xfff0a0), 0.35f); // 해 반사
                    if (Box(p, 0.32f, 0.24f, 0.68f, 0.31f) || Tri(p, new Vector2(0.32f, 0.24f), new Vector2(0.32f, 0.31f), new Vector2(0.24f, 0.31f)) || Tri(p, new Vector2(0.68f, 0.24f), new Vector2(0.68f, 0.31f), new Vector2(0.76f, 0.31f))) col = Hex(0x6b3a1e);
                    if (Box(p, 0.3f, 0.29f, 0.7f, 0.31f)) col = Hex(0xf2f2f2);
                    if (Line(p, 0.5f, 0.31f, 0.5f, 0.78f, 0.008f)) col = Hex(0x3b2410);
                    if (Tri(p, new Vector2(0.515f, 0.34f), new Vector2(0.515f, 0.76f), new Vector2(0.69f, 0.34f))) col = Color.white;
                    if (Tri(p, new Vector2(0.485f, 0.37f), new Vector2(0.485f, 0.7f), new Vector2(0.35f, 0.37f))) col = Hex(0xe85d5d);
                    if (Tri(p, new Vector2(0.51f, 0.78f), new Vector2(0.51f, 0.84f), new Vector2(0.58f, 0.81f))) col = Hex(0xffd126);
                    if (Line(p, 0.2f, 0.75f, 0.23f, 0.73f, 0.007f) || Line(p, 0.23f, 0.73f, 0.26f, 0.75f, 0.007f)) col = Hex(0x333333);
                    break;
                }
                case 6: // 달밤의 산
                {
                    col = Color.Lerp(Hex(0x5b3a8a), Hex(0x0c1033), v);
                    if (Star(p, px)) col = Color.white;
                    if (Circle(p, 0.78f, 0.8f, 0.09f) && !Circle(p, 0.82f, 0.83f, 0.075f)) col = Hex(0xfff3b0);
                    var a1 = new Vector2(-0.05f, 0.18f); var p1 = new Vector2(0.33f, 0.66f); var b1 = new Vector2(0.72f, 0.18f);
                    var a2 = new Vector2(0.38f, 0.18f); var p2 = new Vector2(0.72f, 0.56f); var b2 = new Vector2(1.08f, 0.18f);
                    if (Tri(p, a2, p2, b2)) col = v > p2.y - 0.09f ? Hex(0xeef2ff) : Color.Lerp(Hex(0x3a3d6b), Hex(0x575b94), (u - 0.38f) / 0.7f);
                    if (Tri(p, a1, p1, b1)) col = v > p1.y - 0.1f ? Color.white : Color.Lerp(Hex(0x4a4f86), Hex(0x2d3060), (u + 0.05f) / 0.77f);
                    if (v < 0.2f) col = Hex(0x14301f);
                    foreach (var tx in new[] { 0.08f, 0.17f, 0.84f, 0.93f })
                        if (Tri(p, new Vector2(tx - 0.05f, 0.12f), new Vector2(tx + 0.05f, 0.12f), new Vector2(tx, 0.34f))) col = Hex(0x1d4d2e);
                    break;
                }
                case 7: // 꽃밭
                {
                    col = v > 0.42f ? Color.Lerp(Hex(0xe8f7ff), Hex(0x8fd0ff), (v - 0.42f) / 0.58f) : Color.Lerp(Hex(0x2f8a2f), Hex(0x6ccf52), v / 0.42f);
                    if (Circle(p, 0.5f, 0.84f, 0.09f)) col = Hex(0xffd126);
                    if (Circle(p, 0.47f, 0.86f, dot * 0.8f) || Circle(p, 0.53f, 0.86f, dot * 0.8f)) col = Hex(0x5a3a00);
                    var fl = new (float x, float y, int c)[] { (0.15f, 0.36f, 0xe53935), (0.38f, 0.26f, 0xffd126), (0.62f, 0.38f, 0x8e44ad), (0.85f, 0.27f, 0xff7eb6), (0.27f, 0.12f, 0xff8c1a), (0.73f, 0.12f, 0x3f51e4) };
                    foreach (var f in fl)
                    {
                        if (Line(p, f.x, 0f, f.x, f.y, 0.01f)) col = Hex(0x1f6b1f);
                        if (Ellipse(p, f.x + 0.04f, f.y * 0.5f, 0.035f, 0.015f)) col = Hex(0x2e8b2e);
                    }
                    foreach (var f in fl)
                    {
                        for (int k = 0; k < 5; k++)
                        {
                            float ang = k * Mathf.PI * 2f / 5f + 0.3f;
                            if (Circle(p, f.x + Mathf.Cos(ang) * 0.05f, f.y + Mathf.Sin(ang) * 0.05f, 0.04f)) col = Hex(f.c);
                        }
                        if (Circle(p, f.x, f.y, 0.028f)) col = Hex(0xfff3b0);
                    }
                    // 나비
                    if (Ellipse(p, 0.27f, 0.62f, 0.04f, 0.05f) || Ellipse(p, 0.33f, 0.62f, 0.04f, 0.05f)) col = Hex(0x29a3e0);
                    if (Line(p, 0.3f, 0.58f, 0.3f, 0.66f, 0.008f)) col = Hex(0x222222);
                    break;
                }
                case 8: // 수박
                {
                    col = Color.Lerp(Hex(0xfff8d6), Hex(0xffe08a), v);
                    if (v < 0.3f) col = (((int)(u * 10f) + (int)(v * 10f)) % 2 == 0) ? Hex(0xe84a4a) : Hex(0xffffff);
                    float r = (p - new Vector2(0.5f, 0.3f)).magnitude;
                    if (v >= 0.3f && r < 0.42f)
                    {
                        col = r > 0.38f ? Hex(0x2e7d32) : r > 0.345f ? Hex(0xc8f2b0) : Hex(0xf2464f);
                        if (r > 0.38f && ((int)(Mathf.Atan2(v - 0.3f, u - 0.5f) * 12f)) % 2 == 0) col = Hex(0x1b5e20);
                        if (r < 0.32f)
                            foreach (var sd in new[] { (0.36f, 0.42f), (0.5f, 0.45f), (0.64f, 0.42f), (0.42f, 0.55f), (0.58f, 0.55f), (0.5f, 0.62f), (0.3f, 0.36f), (0.7f, 0.36f) })
                                if (Ellipse(p, sd.Item1, sd.Item2, Mathf.Max(0.014f, px * 0.6f), Mathf.Max(0.022f, px * 0.8f))) col = Hex(0x1a1a1a);
                    }
                    if (Circle(p, 0.85f, 0.85f, 0.07f)) col = Hex(0xffb300);
                    break;
                }
                case 9: // 모닥불
                {
                    col = Color.Lerp(Hex(0x2a1838), Hex(0x070815), v);
                    if (Star(p, px)) col = Color.white;
                    if (v < 0.25f) col = Color.Lerp(Hex(0x1e1a12), Hex(0x3a2f1d), v / 0.25f);
                    float glow = (p - new Vector2(0.5f, 0.3f)).magnitude;
                    if (glow < 0.4f) col = Color.Lerp(col, Hex(0xff8a1a), (0.4f - glow) / 0.4f * 0.35f);
                    foreach (var st in new[] { (0.22f, 0.14f), (0.3f, 0.08f), (0.7f, 0.08f), (0.78f, 0.14f), (0.5f, 0.06f) })
                        if (Ellipse(p, st.Item1, st.Item2, 0.05f, 0.03f)) col = Hex(0x6d6d6d);
                    if (Line(p, 0.3f, 0.14f, 0.7f, 0.27f, 0.03f) || Line(p, 0.7f, 0.14f, 0.3f, 0.27f, 0.03f)) col = Hex(0x6b4423);
                    if (Line(p, 0.3f, 0.14f, 0.7f, 0.27f, 0.012f) || Line(p, 0.7f, 0.14f, 0.3f, 0.27f, 0.012f)) col = Hex(0x8a5a2e);
                    if (v > 0.22f && v < 0.75f)
                    {
                        float k = (v - 0.22f) / 0.53f;
                        float width = 0.17f * Mathf.Pow(1f - k, 0.7f) * (1f + 0.18f * Mathf.Sin(v * 28f));
                        float dx = Mathf.Abs(u - 0.5f - 0.03f * Mathf.Sin(v * 12f));
                        if (dx < width) col = Hex(0xff5a1a);
                        if (dx < width * 0.62f && v < 0.62f) col = Hex(0xffa41a);
                        if (dx < width * 0.3f && v < 0.45f) col = Hex(0xfff3a0);
                    }
                    if (Circle(p, 0.38f, 0.8f, dot * 0.8f) || Circle(p, 0.6f, 0.86f, dot * 0.8f) || Circle(p, 0.55f, 0.78f, dot * 0.7f)) col = Hex(0xffa41a);
                    break;
                }
            }
            return col;
        }

        // 그림의 (c0, rTop)부터 cells x cells 칸을 dst에 그린다. rTop은 위에서부터 센다. step칸씩 건너뛰며 그릴 수 있다(작은 미리보기용).
        // 같은 색이 가로로 이어지면 한 번에 그려서 그리기 횟수를 줄인다.
        private static void DrawPicture(Color[] pic, int res, int c0, int rTop, int cells, Rect dst, int step = 1)
        {
            int n = cells / step;
            float cw = dst.width / n, ch = dst.height / n;
            for (int r = 0; r < n; r++)
            {
                int py = res - 1 - (rTop + r * step);
                int start = 0;
                for (int c = 1; c <= n; c++)
                {
                    if (c < n && pic[py * res + c0 + c * step] == pic[py * res + c0 + start * step]) continue;
                    GUI.color = pic[py * res + c0 + start * step];
                    GUI.DrawTexture(new Rect(dst.x + start * cw, dst.y + r * ch, (c - start) * cw + 0.6f, ch + 0.6f), Texture2D.whiteTexture);
                    start = c;
                }
            }
        }
        // ── quiz ──
        private void ShowQuestion()
        {
            var (q, choices, answer) = _quiz[_quizAt % _quiz.Count];
            // 보기 순서를 섞는다.
            var order = new List<int>();
            for (int i = 0; i < choices.Length; i++) order.Insert(Random.Range(0, order.Count + 1), i);
            _shown = new string[choices.Length];
            for (int i = 0; i < order.Count; i++) { _shown[i] = choices[order[i]]; if (order[i] == answer) _shownAnswer = i; }
            _pick = 0;
        }

        private void TickQuiz(Keyboard kb)
        {
            if (kb.upArrowKey.wasPressedThisFrame || kb.wKey.wasPressedThisFrame) _pick = (_pick + _shown.Length - 1) % _shown.Length;
            if (kb.downArrowKey.wasPressedThisFrame || kb.sKey.wasPressedThisFrame) _pick = (_pick + 1) % _shown.Length;
            if (!(kb.spaceKey.wasPressedThisFrame || kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)) return;
            if (_pick == _shownAnswer)
            {
                _done++;
                Flash(true, "정답!");
                if (_done >= Stages) { Win(); return; }
            }
            else
            {
                string right = _shown[_shownAnswer];
                _done = _missReset ? 0 : Math.Max(0, _done - 1);
                _lockUntil = Time.unscaledTime + _quizMissLock;
                Flash(false, $"오답! 정답: {right}");
                _flashUntil = _lockUntil;
            }
            _quizAt++;
            ShowQuestion();
        }

        // ── 화면 ──
        public void OnGUI()
        {
            if (!Locked) return;
            _title ??= new GUIStyle(GUI.skin.label) { fontSize = 24, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false };
            _hint ??= new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false };
            _big ??= new GUIStyle(GUI.skin.label) { fontSize = 28, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false };
            _tileNum ??= new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.UpperLeft };
            _quizQ ??= new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            _quizC ??= new GUIStyle(GUI.skin.label) { fontSize = 20, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip };
            var old = GUI.color;

            if (!_open)
            {
                // 미니게임 창이 닫혀 있으면 할 일만 알려 준다.
                var r = new Rect((Screen.width - 420f) / 2f, Screen.height * 0.78f, 420f, 34f);
                GUI.color = new Color(0f, 0f, 0f, 0.7f);
                GUI.DrawTexture(r, Texture2D.whiteTexture);
                GUI.color = new Color(1f, 0.8f, 0.3f);
                GUI.Label(r, "정전! 차단기로 가서 고치세요", _hint);
                GUI.color = old;
                return;
            }

            switch (Kind)
            {
                case Mode.Timing: DrawTiming(); break;
                case Mode.Slide: DrawSlide(); break;
                case Mode.Quiz: DrawQuiz(); break;
            }
            GUI.color = old;
        }

        private bool Flashing => Time.unscaledTime < _flashUntil;

        private void Frame(Rect r, string title)
        {
            bool flash = Flashing;
            GUI.color = flash ? (_flashGood ? new Color(0.1f, 0.35f, 0.1f, 0.9f) : new Color(0.45f, 0.08f, 0.05f, 0.9f)) : new Color(0f, 0f, 0f, 0.85f);
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = new Color(1f, 0.85f, 0.3f);
            // 제목이 창보다 길면 글자를 줄여서 창 안에 맞춘다 (24 → 최소 14).
            int ts = 24; _title.fontSize = ts;
            while (ts > 14 && _title.CalcSize(new GUIContent(title)).x > r.width - 24f) _title.fontSize = --ts;
            GUI.Label(new Rect(r.x, r.y + 6f, r.width, 32f), title, _title);
            _title.fontSize = 24;
            GUI.color = new Color(1f, 1f, 1f, 0.55f);
            GUI.Label(new Rect(r.x, r.yMax - 26f, r.width - 10f, 22f), "[ESC / E] 그만하기 (진행도는 남아요)", new GUIStyle(_hint) { fontSize = 13, alignment = TextAnchor.MiddleRight });
        }

        private void Message(Rect r, string normal)
        {
            bool flash = Flashing;
            GUI.color = flash ? (_flashGood ? new Color(0.5f, 1f, 0.5f) : new Color(1f, 0.45f, 0.35f)) : Color.white;
            GUI.Label(r, flash ? _flashText : normal, flash ? _big : _hint);
        }

        private void Lamps(float cx, float y)
        {
            // 단계가 많아도 창(약 480px) 안에 들어가도록 칸을 줄인다.
            float gap = Stages > 10 ? 4f : 8f;
            float lw = Mathf.Min(22f, (480f - gap * (Stages - 1)) / Stages), total = Stages * lw + (Stages - 1) * gap;
            float lx = cx - total / 2f;
            for (int i = 0; i < Stages; i++)
            {
                bool bossLamp = Kind == Mode.Timing && Stages >= 2 && i == Stages - 1;
                GUI.color = i < _done ? new Color(1f, 0.85f, 0.3f) : bossLamp ? new Color(1f, 0.2f, 0.15f, 0.8f) : new Color(1f, 1f, 1f, 0.2f);
                GUI.DrawTexture(new Rect(lx + i * (lw + gap), bossLamp ? y - 3f : y, lw, bossLamp ? 22f : 16f), Texture2D.whiteTexture);
            }
        }

        private void DrawTiming()
        {
            const float w = 540f, h = 190f;
            float x = (Screen.width - w) / 2f, y = Screen.height * 0.58f;
            bool boss = IsBoss;
            if (boss)
            {
                // 최종 점검: 빨간 테두리가 두근거린다.
                float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 8f);
                GUI.color = new Color(1f, 0.15f, 0.1f, 0.5f + 0.4f * pulse);
                float b = 4f + 3f * pulse;
                GUI.DrawTexture(new Rect(x - b, y - b, w + b * 2f, h + b * 2f), Texture2D.whiteTexture);
            }
            Frame(new Rect(x, y, w, h), boss ? "최종 점검!" : $"차단기 수리  {_done} / {Stages}");
            Message(new Rect(x, y + 36f, w, 42f), boss ? "마지막 한 번! 초록 칸에 [스페이스바]!" : "바늘이 초록 칸에 있을 때 [스페이스바]!");
            float bx = x + 30f, bw = w - 60f, by = y + 82f, bh = 34f;
            GUI.color = new Color(0.25f, 0.25f, 0.25f, 1f);
            GUI.DrawTexture(new Rect(bx, by, bw, bh), Texture2D.whiteTexture);
            GUI.color = new Color(0.25f, 0.85f, 0.3f, 1f);
            GUI.DrawTexture(new Rect(bx + bw * _zoneStart, by, bw * _zoneWidth, bh), Texture2D.whiteTexture);
            GUI.color = Time.unscaledTime < _lockUntil ? new Color(0.6f, 0.6f, 0.6f) : Color.white;
            GUI.DrawTexture(new Rect(bx + bw * _needle - 3f, by - 8f, 6f, bh + 16f), Texture2D.whiteTexture);
            Lamps(x + w / 2f, y + h - 56f);
        }

        private void DrawSlide()
        {
            const float board = 330f, thumb = 130f, pad = 24f;
            float w = pad * 3 + board + thumb, h = board + 120f;
            float x = (Screen.width - w) / 2f, y = (Screen.height - h) / 2f;
            // 사진이 그리기 직전에 사라졌으면(텍스처가 지워짐) 내장 그림으로 바꾼다.
            bool photo = _photo != null && PuzzlePhotos.IsCurrent(_photo);
            if (_photo != null && !photo) { MelonLoader.MelonLogger.Warning("[PotatoDonation] 퍼즐 사진이 사라져서 내장 그림으로 바꿉니다."); _photo = null; }
            Frame(new Rect(x, y, w, h), $"그림 퍼즐: {(photo ? PuzzlePhotos.NameOf(_photo) : PictureNames[_pic])}");
            Message(new Rect(x, y + 38f, w, 28f), "[방향키 / WASD]로 조각을 밀어서 그림을 맞추세요");
            int n = _size; float cell = board / n;
            int per = Mathf.Max(6, 40 / n), res = per * n; // 조각 하나에 per x per 칸 (4x4면 10x10)
            var pic = Picture(_pic, res);
            bool paint = Event.current == null || Event.current.type == EventType.Repaint; // 칸이 많아서 그리기 이벤트에서만 그린다
            float bx = x + pad, by = y + 72f;
            GUI.color = new Color(0.12f, 0.12f, 0.12f, 1f);
            GUI.DrawTexture(new Rect(bx - 3f, by - 3f, board + 6f, board + 6f), Texture2D.whiteTexture);
            for (int i = 0; i < _board.Length; i++)
            {
                int piece = _board[i];
                if (piece == n * n - 1) continue; // 빈칸
                int pr = piece / n, pc = piece % n; // 조각의 원래 자리
                int r = i / n, c = i % n;           // 지금 자리
                var dst = new Rect(bx + c * cell + 1.5f, by + r * cell + 1.5f, cell - 3f, cell - 3f);
                if (paint) { if (photo) PuzzlePhotos.Draw(dst, pc, pr, n); else DrawPicture(pic, res, pc * per, pr * per, per, dst); }
                GUI.color = new Color(0f, 0f, 0f, 0.75f);
                GUI.Label(new Rect(dst.x + 5f, dst.y + 3f, 30f, 22f), (piece + 1).ToString(), _tileNum);
                GUI.color = Color.white;
                GUI.Label(new Rect(dst.x + 4f, dst.y + 2f, 30f, 22f), (piece + 1).ToString(), _tileNum);
            }
            // 완성 그림
            float tx = bx + board + pad, ty = by;
            GUI.color = new Color(1f, 1f, 1f, 0.8f);
            GUI.Label(new Rect(tx, ty, thumb, 22f), "완성 그림", new GUIStyle(_hint) { fontSize = 15 });
            GUI.color = new Color(1f, 0.85f, 0.3f);
            GUI.Label(new Rect(tx, ty + 26f + thumb + 8f, thumb, 24f), $"{_moves}번 움직임", new GUIStyle(_hint) { fontSize = 15 });
            if (paint) { if (photo) PuzzlePhotos.Draw(new Rect(tx, ty + 26f, thumb, thumb), 0, 0, 1); else DrawPicture(pic, res, 0, 0, res, new Rect(tx, ty + 26f, thumb, thumb), res % 2 == 0 ? 2 : 1); }
        }

        private void DrawQuiz()
        {
            const float w = 620f, h = 330f;
            float x = (Screen.width - w) / 2f, y = (Screen.height - h) / 2f;
            Frame(new Rect(x, y, w, h), $"차단기 수리 - 상식 퀴즈  {_done} / {Stages}");
            var (q, _, _) = _quiz[_quizAt % _quiz.Count];
            bool locked = Time.unscaledTime < _lockUntil;
            if (Flashing) Message(new Rect(x, y + 40f, w, 70f), "");
            else { GUI.color = Color.white; GUI.Label(new Rect(x + 20f, y + 40f, w - 40f, 70f), q, _quizQ); }
            float cy = y + 118f;
            for (int i = 0; i < _shown.Length; i++)
            {
                var r = new Rect(x + 40f, cy + i * 42f, w - 80f, 36f);
                bool sel = i == _pick;
                GUI.color = sel ? new Color(1f, 0.85f, 0.3f, locked ? 0.25f : 0.45f) : new Color(1f, 1f, 1f, 0.08f);
                GUI.DrawTexture(r, Texture2D.whiteTexture);
                GUI.color = sel ? new Color(1f, 0.95f, 0.6f) : Color.white;
                GUI.Label(new Rect(r.x + 12f, r.y, r.width - 24f, r.height), $"{(sel ? "> " : "   ")}{i + 1}. {_shown[i]}", _quizC);
            }
            GUI.color = new Color(1f, 1f, 1f, 0.7f);
            GUI.Label(new Rect(x, y + h - 58f, w, 24f), locked ? "잠깐 기다리세요..." : "[방향키 / W·S] 고르기   [스페이스바 / 엔터] 답하기", new GUIStyle(_hint) { fontSize = 15 });
            Lamps(x + w / 2f, y + h - 30f);
        }
    }

    // 후원 정전 중에는 메인 차단기를 그냥 올릴 수 없다. 올리려 하면 수리 미니게임을 연다.
    // 게임 API: PowerSwitch.Toggle() / PowerSwitch.Set(bool on, bool playSound), PowerSwitch.IsMain / IsOn
    [HarmonyPatch(typeof(PowerSwitch), nameof(PowerSwitch.Toggle))]
    internal static class PowerToggleLock
    {
        private static bool Prefix(PowerSwitch __instance)
        {
            if (!PowerMinigame.Locked || __instance == null || !__instance.IsMain || __instance.IsOn) return true;
            PowerMinigame.RequestOpen(__instance);
            return false;
        }
    }

    [HarmonyPatch(typeof(PowerSwitch), nameof(PowerSwitch.Set))]
    internal static class PowerSetLock
    {
        private static bool Prefix(PowerSwitch __instance, bool on)
        {
            if (!on || !PowerMinigame.Locked || __instance == null || !__instance.IsMain || __instance.IsOn) return true;
            PowerMinigame.RequestOpen(__instance);
            return false;
        }
    }
}
