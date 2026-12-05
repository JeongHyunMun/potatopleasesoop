using System;
using UnityEngine;
using UnityEngine.InputSystem;

namespace PotatoDonation
{
    // ── 퍼즐 사진 크래시 진단 (시험용) ────────────────────────────────────
    // 사진 퍼즐에서 게임이 꺼지는 원인을 단계별로 나눠 보려고 넣었다. 키는 Ctrl+Shift를 누른 채로만 동작한다.
    //   Ctrl+Shift+1  사진 하나 불러오기만 (화면에 안 그림)
    //   Ctrl+Shift+2  .NET 메모리 정리 강제 실행 (GC + 종료자) → 불러온 직후 이걸로 꺼지면 "메모리 정리" 문제
    //   Ctrl+Shift+3  화면 왼쪽 위에 사진 미리보기 켜기/끄기 → 이걸로 꺼지면 "그리기" 문제
    // 사진이 불러와져 있는 동안 2초마다 상태를 로그에 남긴다 (꺼진 시점을 찾기 위해).
    internal static class PuzzleDebug
    {
        private static bool _preview;
        private static float _nextBeat;
        private static int _frames;
        private static bool _firstDrawLogged;

        private static void Log(string m) => MelonLoader.MelonLogger.Msg($"[퍼즐진단] {m}");

        public static void Tick()
        {
            var kb = Keyboard.current;
            bool mods = kb != null && (kb.leftCtrlKey.isPressed || kb.rightCtrlKey.isPressed) && (kb.leftShiftKey.isPressed || kb.rightShiftKey.isPressed);
            if (mods && kb.digit1Key.wasPressedThisFrame)
            {
                Log("1) 사진 불러오기 시작");
                string p = PuzzlePhotos.PickAndLoad();
                Log(p == null ? "1) 불러온 사진 없음 (폴더 비었거나 실패)" : $"1) 불러오기 끝: {System.IO.Path.GetFileName(p)}, Ready={PuzzlePhotos.Ready}");
            }
            if (mods && kb.digit2Key.wasPressedThisFrame)
            {
                Log($"2) GC 강제 실행 시작 (지금까지 GC 횟수 0/1/2 = {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)})");
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                Log($"2) GC 끝. 사진 Ready={PuzzlePhotos.Ready}");
            }
            if (mods && kb.digit3Key.wasPressedThisFrame)
            {
                _preview = !_preview; _firstDrawLogged = false; _frames = 0;
                Log(_preview ? "3) 미리보기 켬 (다음 화면 그리기부터 사진을 그림)" : "3) 미리보기 끔");
            }
            if (Time.unscaledTime >= _nextBeat && PuzzlePhotos.HasTexture)
            {
                _nextBeat = Time.unscaledTime + 2f;
                Log($"상태: Ready={PuzzlePhotos.Ready}, 미리보기={_preview}, 그린 프레임={_frames}, GC 0/1/2 = {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
            }
        }

        public static void OnGUI()
        {
            if (!_preview) return;
            if (Event.current != null && Event.current.type != EventType.Repaint) return;
            if (!PuzzlePhotos.Ready) return;
            if (!_firstDrawLogged) { _firstDrawLogged = true; Log("3) 첫 그리기 직전"); }
            PuzzlePhotos.Draw(new Rect(20f, 20f, 200f, 200f), 0, 0, 1);
            _frames++;
            if (_frames == 1) Log("3) 첫 그리기 끝");
        }
    }
}
