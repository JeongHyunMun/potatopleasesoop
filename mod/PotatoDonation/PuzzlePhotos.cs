using System;
using System.Collections.Generic;
using System.IO;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace PotatoDonation
{
    // ── 그림 퍼즐 사진 ─────────────────────────────────────────────────
    // 게임 폴더의 UserData\PotatoDonationPuzzle 에 넣은 사진(.png/.jpg/.jpeg)을 슬라이딩 그림 퍼즐 그림으로 쓴다.
    // 사진이 하나도 없거나, 불러오지 못했거나, 설정에서 껐으면(PotatoDonation.json의 PuzzlePhotos=false) 모드에 내장된 그림을 쓴다.
    // 사진 이름(파일 이름에서 확장자를 뺀 것)이 퍼즐 제목에 나온다. 사진은 가운데를 정사각형으로 잘라서 쓴다.
    //
    // 예전에 모드가 만든 Texture2D를 그리다가 게임이 꺼진 적이 있어서(IL2CPP AccessViolation) 아래처럼 지킨다.
    //   - 사진은 OnGUI가 아니라 게임 프레임(퍼즐을 섞을 때)에서만 불러오고, 텍스처는 정적 필드에 계속 붙잡아 둔다.
    //   - HideAndDontSave로 Unity가 장면을 바꿀 때 지우지 못하게 한다.
    //   - 그리기 직전마다 살아 있는지(WasCollected, Unity null) 확인하고, 사라졌으면 내장 그림으로 바꾼다.
    //   - 다른 사진으로 바꿀 때 이전 텍스처는 게임 프레임에서 지운다 (그리는 도중에 지우지 않는다).
    internal static class PuzzlePhotos
    {
        public static bool Enabled = true;      // PotatoDonation.json의 PuzzlePhotos
        private const long MaxFileBytes = 10L * 1024 * 1024;
        private static readonly string[] Exts = { ".png", ".jpg", ".jpeg" };
        private static Texture2D _tex;
        private static string _texPath;
        private static string _lastPath;
        private static Il2CppStructArray<byte> _keepData;
        private static readonly List<Texture2D> _retired = new List<Texture2D>(); // 다음 프레임에 지울 텍스처

        public static string Folder => Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "PotatoDonationPuzzle");

        public static List<string> Files()
        {
            var list = new List<string>();
            try
            {
                if (!Directory.Exists(Folder)) return list;
                foreach (var f in Directory.GetFiles(Folder))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (Array.IndexOf(Exts, ext) < 0) continue;
                    try { if (new FileInfo(f).Length is > 0 and <= MaxFileBytes) list.Add(f); } catch { }
                }
                list.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception e) { MelonLoader.MelonLogger.Warning($"[PotatoDonation] 퍼즐 사진 폴더를 읽지 못했습니다: {e.Message}"); }
            return list;
        }

        public static string NameOf(string path)
        {
            string n = Path.GetFileNameWithoutExtension(path) ?? "사진";
            return n.Length > 20 ? n.Substring(0, 20) : n;
        }

        // 사진 하나를 무작위로 골라 불러온다 (바로 전 사진은 피한다). 실패하면 null → 내장 그림을 쓴다.
        // 게임 프레임(Update)에서만 부른다.
        public static string PickAndLoad()
        {
            if (!Enabled) return null;
            var files = Files();
            if (files.Count == 0) return null;
            int i = Random.Range(0, files.Count);
            if (files.Count > 1 && string.Equals(files[i], _lastPath, StringComparison.OrdinalIgnoreCase)) i = (i + 1 + Random.Range(0, files.Count - 1)) % files.Count;
            // 불러오지 못한 사진은 건너뛰고 다음 사진을 시도한다.
            for (int k = 0; k < files.Count; k++)
            {
                string path = files[(i + k) % files.Count];
                if (Load(path)) { _lastPath = path; return path; }
            }
            return null;
        }

        private static bool Load(string path)
        {
            if (string.Equals(path, _texPath, StringComparison.OrdinalIgnoreCase) && Ready) return true;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                MelonLoader.MelonLogger.Msg($"[퍼즐진단] 파일 읽음 {bytes.Length:N0}바이트 → 텍스처 만들기");
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                var data = (Il2CppStructArray<byte>)bytes;
                _keepData = data; // 진단: 변환한 배열을 붙잡아 둔다 (종료자가 늦게 돌면서 생기는 문제인지 확인)
                MelonLoader.MelonLogger.Msg("[퍼즐진단] LoadImage 호출");
                bool ok = ImageConversion.LoadImage(tex, data, true);
                MelonLoader.MelonLogger.Msg($"[퍼즐진단] LoadImage 결과 {ok}");
                if (!ok || tex.width < 8 || tex.height < 8)
                {
                    Object.Destroy(tex);
                    MelonLoader.MelonLogger.Warning($"[PotatoDonation] 퍼즐 사진을 읽지 못했습니다 (PNG/JPG가 맞는지 확인): {Path.GetFileName(path)}");
                    return false;
                }
                tex.filterMode = FilterMode.Bilinear;
                tex.wrapMode = TextureWrapMode.Clamp;
                if (_tex != null) _retired.Add(_tex);
                _tex = tex; _texPath = path;
                MelonLoader.MelonLogger.Msg($"[PotatoDonation] 퍼즐 사진: {Path.GetFileName(path)} ({tex.width}x{tex.height})");
                return true;
            }
            catch (Exception e)
            {
                MelonLoader.MelonLogger.Warning($"[PotatoDonation] 퍼즐 사진 불러오기 실패 ({Path.GetFileName(path)}): {e.Message}");
                return false;
            }
        }

        // 지금 그릴 수 있는 사진 텍스처가 있는지 (관리 쪽 참조 → 수집 여부 → Unity 쪽 파괴 여부 순서로 확인).
        public static bool Ready
        {
            get
            {
                try { return (object)_tex != null && !_tex.WasCollected && _tex != null; }
                catch { return false; }
            }
        }

        public static bool HasTexture => (object)_tex != null;

        public static bool IsCurrent(string path) => path != null && string.Equals(path, _texPath, StringComparison.OrdinalIgnoreCase) && Ready;

        // 게임 프레임에서 부른다: 바꿔치기한 이전 텍스처를 지운다.
        public static void Tick()
        {
            if (_retired.Count == 0) return;
            foreach (var t in _retired) { try { if ((object)t != null && !t.WasCollected && t != null) Object.Destroy(t); } catch { } }
            _retired.Clear();
        }

        // 사진의 가운데 정사각형 중 (col, rowTop) 조각을 dst에 그린다. n = 한 줄 조각 수. n=1이면 전체.
        public static void Draw(Rect dst, int col, int rowTop, int n)
        {
            var tex = _tex;
            float w = tex.width, h = tex.height;
            float su = w >= h ? h / w : 1f, sv = w >= h ? 1f : w / h;
            float u0 = (1f - su) / 2f, v0 = (1f - sv) / 2f;
            // 텍스처 좌표는 아래가 0이다.
            var uv = new Rect(u0 + col * su / n, v0 + sv - (rowTop + 1) * sv / n, su / n, sv / n);
            GUI.color = Color.white;
            GUI.DrawTextureWithTexCoords(dst, tex, uv);
        }
    }
}
