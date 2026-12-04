using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PotatoDonation
{
    // 직접 지급 창이 열려 있는 동안 게임 입력을 막는다. 게임은 이동·점프·메뉴를 PlayerInputReader에서 읽는다.
    //  - 이동: PlayerInputReader.Move → (0, 0). W/S·방향키로 창을 조작해도 캐릭터가 움직이지 않는다.
    //  - 점프: OnJumpPerformed 건너뜀 (스페이스바)
    //  - 게임 메뉴: OnMenuPerformed 건너뜀. ESC로 창을 닫을 때 게임 설정창이 같이 열리지 않는다 (닫은 뒤 0.4초까지).
    [HarmonyLib.HarmonyPatch(typeof(Il2CppPotatoPeeler.PlayerInputReader), nameof(Il2CppPotatoPeeler.PlayerInputReader.Move), HarmonyLib.MethodType.Getter)]
    internal static class GrantMenuBlockMove
    {
        private static void Postfix(ref Vector2 __result) { if (GrantMenu.IsOpen) __result = Vector2.zero; }
    }
    [HarmonyLib.HarmonyPatch(typeof(Il2CppPotatoPeeler.PlayerInputReader), "OnJumpPerformed")]
    internal static class GrantMenuBlockJump
    {
        private static bool Prefix() => !GrantMenu.IsOpen;
    }
    [HarmonyLib.HarmonyPatch(typeof(Il2CppPotatoPeeler.PlayerInputReader), "OnMenuPerformed")]
    internal static class GrantMenuBlockMenu
    {
        private static bool Prefix() => !GrantMenu.BlocksGameInput;
    }

    // F7: 스트리머 직접 지급 창. 보상표의 별풍선 개수 목록(서버가 줌)에서 하나를 골라 실제 후원과 같은 경로로 지급한다.
    // 누락된 후원을 스트리머가 직접 채울 때 쓴다. 관리자 페이지에 누가 무엇을 지급했는지 3일 동안 남는다.
    // 조작은 키보드만 쓴다 (마우스 클릭은 게임의 잡기와 겹친다): ↑/↓ 또는 W/S 고르기, Enter 두 번 지급, F7·ESC·Backspace 닫기.
    // 창이 열려 있는 동안 게임 입력(이동·점프·ESC 메뉴)은 GrantMenuInputPatches가 막는다.
    public class GrantMenu
    {
        public struct Item { public int Count; public string Label; }
        public static bool IsOpen { get; private set; }
        // 창을 닫은 직후 잠깐 동안도 게임 메뉴(ESC)를 막는다. ESC로 닫을 때 같은 키가 게임 설정창을 여는 것을 막기 위해서다.
        private static float _closedAt = -999f;
        public static bool BlocksGameInput => IsOpen || Time.unscaledTime - _closedAt < 0.4f;

        private readonly Func<System.Threading.Tasks.Task<(bool approved, List<Item> items)>> _load;
        private readonly Func<int, System.Threading.Tasks.Task<string>> _grant; // 성공이면 null, 실패면 이유
        private readonly ConcurrentQueue<Action> _main = new ConcurrentQueue<Action>(); // 백그라운드 결과를 메인 스레드에서 반영
        private List<Item> _items = new List<Item>();
        private bool _approved = true, _loading, _busy;
        private string _status;
        private int _pick, _armed = -1;
        private float _armedUntil, _openedAt;
        private GUIStyle _title, _row, _rowRight, _hint;

        public GrantMenu(Func<System.Threading.Tasks.Task<(bool, List<Item>)>> load, Func<int, System.Threading.Tasks.Task<string>> grant) { _load = load; _grant = grant; }

        public void Toggle() { if (IsOpen) Close(); else Open(); }

        private void Open()
        {
            IsOpen = true; _openedAt = Time.unscaledTime; _armed = -1; _status = "목록을 불러오는 중..."; _loading = true;
            System.Threading.Tasks.Task.Run(async () =>
            {
                try
                {
                    var (approved, items) = await _load();
                    _main.Enqueue(() => { _approved = approved; _items = items; _pick = Math.Min(_pick, Math.Max(0, items.Count - 1)); _loading = false; _status = items.Count == 0 ? "보상표에 지급할 항목이 없습니다." : null; });
                }
                catch (Exception e) { _main.Enqueue(() => { _loading = false; _status = $"목록을 불러오지 못했습니다: {Short(e.Message)}"; }); }
            });
        }
        public void Close() { if (IsOpen) _closedAt = Time.unscaledTime; IsOpen = false; _armed = -1; }

        private static string Short(string m) { int i = m.IndexOf("\"error\":\"", StringComparison.Ordinal); if (i >= 0) { int s = i + 9, e = m.IndexOf('"', s); if (e > s) return m.Substring(s, e - s); } return m.Length > 80 ? m.Substring(0, 80) : m; }

        // 매 프레임 (메인 스레드). F7 처리는 Mod.OnUpdate가 한다.
        public void Tick()
        {
            while (_main.TryDequeue(out var a)) a();
            if (!IsOpen) return;
            var kb = Keyboard.current;
            if (kb == null) return;
            if (Time.unscaledTime - _openedAt > 0.2f && (kb.escapeKey.wasPressedThisFrame || kb.backspaceKey.wasPressedThisFrame)) { Close(); return; }
            if (_loading || _items.Count == 0) return;
            if (kb.upArrowKey.wasPressedThisFrame || kb.wKey.wasPressedThisFrame) { _pick = (_pick + _items.Count - 1) % _items.Count; _armed = -1; }
            if (kb.downArrowKey.wasPressedThisFrame || kb.sKey.wasPressedThisFrame) { _pick = (_pick + 1) % _items.Count; _armed = -1; }
            if (_armed >= 0 && Time.unscaledTime > _armedUntil) _armed = -1;
            if (_busy || !(kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame)) return;
            if (!_approved) { _status = "관리자 승인 대기 중이라 지급할 수 없습니다."; return; }
            if (_armed != _pick) { _armed = _pick; _armedUntil = Time.unscaledTime + 4f; _status = null; return; } // 첫 Enter = 확인
            var item = _items[_pick];
            _armed = -1; _busy = true; _status = $"지급하는 중: {item.Label}";
            System.Threading.Tasks.Task.Run(async () =>
            {
                string err;
                try { err = await _grant(item.Count); } catch (Exception e) { err = Short(e.Message); }
                // 성공하면 창을 닫는다 (결과는 "[직접 지급] ..." 후원 알림으로 뜬다). 실패하면 창에 이유를 보여 준다.
                _main.Enqueue(() => { _busy = false; if (err == null) Close(); else _status = $"지급 실패: {err}"; });
            });
        }

        public void OnGUI()
        {
            if (!IsOpen) return;
            _title ??= new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            _row ??= new GUIStyle(GUI.skin.label) { fontSize = 19, alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip };
            _rowRight ??= new GUIStyle(GUI.skin.label) { fontSize = 16, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight, wordWrap = false };
            _hint ??= new GUIStyle(GUI.skin.label) { fontSize = 15, alignment = TextAnchor.MiddleCenter, wordWrap = true };
            const float w = 640f, rowH = 34f;
            int rows = Math.Max(1, _items.Count);
            float h = 70f + rows * rowH + 96f;
            float x = (Screen.width - w) * 0.5f, y = Mathf.Max(20f, (Screen.height - h) * 0.5f);
            var old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.86f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);
            GUI.color = new Color(0.98f, 0.82f, 0.35f);
            GUI.Label(new Rect(x, y + 10f, w, 36f), "직접 지급 (누락된 후원 채우기)", _title);
            float ry = y + 56f;
            if (_loading || _items.Count == 0)
            {
                GUI.color = Color.white;
                GUI.Label(new Rect(x + 20f, ry, w - 40f, rowH), _status ?? "", _row);
            }
            else
            {
                for (int i = 0; i < _items.Count; i++)
                {
                    bool sel = i == _pick;
                    if (sel)
                    {
                        GUI.color = _armed == i ? new Color(0.95f, 0.45f, 0.25f, 0.55f) : new Color(1f, 1f, 1f, 0.14f);
                        GUI.DrawTexture(new Rect(x + 12f, ry + i * rowH, w - 24f, rowH - 2f), Texture2D.whiteTexture);
                    }
                    GUI.color = sel ? Color.white : new Color(0.8f, 0.85f, 0.9f);
                    string text = $"{(sel ? "▶ " : "   ")}별풍선 {_items[i].Count}개  ·  {_items[i].Label}";
                    GUI.Label(new Rect(x + 22f, ry + i * rowH, w - 44f, rowH), text, _row);
                    if (_armed == i) { GUI.color = Color.white; GUI.Label(new Rect(x + 22f, ry + i * rowH, w - 44f, rowH), "Enter 한 번 더 = 지급", _rowRight); }
                }
            }
            float by = ry + rows * rowH + 8f;
            GUI.color = _approved ? new Color(0.75f, 0.82f, 0.9f) : new Color(1f, 0.6f, 0.45f);
            string info = !_approved ? "관리자 승인 대기 중이라 지급할 수 없습니다." : _status ?? "실제 후원과 똑같이 적용됩니다.\n지급 기록은 운영자에게 3일 동안 보입니다.";
            GUI.Label(new Rect(x + 16f, by, w - 32f, 44f), info, _hint);
            GUI.color = new Color(0.6f, 0.68f, 0.78f);
            GUI.Label(new Rect(x + 16f, by + 46f, w - 32f, 30f), "↑↓/W S 고르기 · Enter 두 번 지급 · F7/ESC 닫기", _hint);
            GUI.color = old;
        }
    }
}
