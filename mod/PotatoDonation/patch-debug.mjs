// 일회용 패치: 퍼즐 진단 연결. 실행 후 지운다.
import fs from 'node:fs';
const edit = (file, pairs) => {
  const f = new URL(file, import.meta.url);
  let t = fs.readFileSync(f, 'utf8');
  const bom = t.charCodeAt(0) === 0xfeff; if (bom) t = t.slice(1);
  const crlf = t.includes('\r\n'); t = t.replace(/\r\n/g, '\n');
  for (const [a, b] of pairs) { const i = t.indexOf(a); if (i < 0) throw new Error(`${file} missing: ${a.slice(0, 70)}`); t = t.slice(0, i) + b + t.slice(i + a.length); }
  if (crlf) t = t.replace(/\n/g, '\r\n');
  fs.writeFileSync(f, (bom ? '\ufeff' : '') + t, 'utf8');
};
edit('./PuzzlePhotos.cs', [
  [`        public static bool IsCurrent(string path)`, `        public static bool HasTexture => (object)_tex != null;

        public static bool IsCurrent(string path)`],
  [`                byte[] bytes = File.ReadAllBytes(path);
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                if (!ImageConversion.LoadImage(tex, (Il2CppStructArray<byte>)bytes, true) || tex.width < 8 || tex.height < 8)`,
   `                byte[] bytes = File.ReadAllBytes(path);
                MelonLoader.MelonLogger.Msg($"[퍼즐진단] 파일 읽음 {bytes.Length:N0}바이트 → 텍스처 만들기");
                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                tex.hideFlags = HideFlags.HideAndDontSave;
                var data = (Il2CppStructArray<byte>)bytes;
                _keepData = data; // 진단: 변환한 배열을 붙잡아 둔다 (종료자가 늦게 돌면서 생기는 문제인지 확인)
                MelonLoader.MelonLogger.Msg("[퍼즐진단] LoadImage 호출");
                bool ok = ImageConversion.LoadImage(tex, data, true);
                MelonLoader.MelonLogger.Msg($"[퍼즐진단] LoadImage 결과 {ok}");
                if (!ok || tex.width < 8 || tex.height < 8)`],
  [`        private static readonly List<Texture2D> _retired`, `        private static Il2CppStructArray<byte> _keepData;
        private static readonly List<Texture2D> _retired`],
]);
edit('./Mod.cs', [
  [`            try { _roulette.OnGUI(); }`, `            try { PuzzleDebug.OnGUI(); } catch (Exception e) { LoggerInstance.Warning($"퍼즐 진단 그리기 오류: {e.Message}"); }
            try { _roulette.OnGUI(); }`],
  [`            if (kb != null && kb.f8Key.wasPressedThisFrame && _inGame) _effects.Crates?.SaveSpotHere();`,
   `            if (kb != null && kb.f8Key.wasPressedThisFrame && _inGame) _effects.Crates?.SaveSpotHere();
            if (_inGame) { try { PuzzleDebug.Tick(); } catch (Exception e) { LoggerInstance.Warning($"퍼즐 진단 오류: {e.Message}"); } }`],
]);
console.log('patched');
