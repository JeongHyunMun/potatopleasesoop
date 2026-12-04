using System;
using Il2CppPotatoPeeler;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace PotatoDonation
{
    // 고깔고깔 대작전: 화면 가운데 작은 원(감자 하나 크기)만 보이고 나머지는 검게 가린다. 화면 전체는 흑백.
    // - 가리기: uGUI Canvas(ScreenSpaceOverlay)에 검은 Image 4장 + 가운데 원 모양 마스크(RawImage).
    //   IMGUI(OnGUI)는 게임 화면에 안 보이는 경우가 있어 게임 UI와 같은 uGUI로 그린다.
    // - 흑백: URP 전역 Volume에 ColorAdjustments.saturation = -100.
    // 오브젝트는 처음 쓸 때 한 번 만들고, 효과가 꺼지면 숨기기만 한다.
    public class ConeVision
    {
        private readonly MelonLoader.MelonLogger.Instance _log;
        private GameObject _root;
        private RectTransform _top, _bottom, _left, _right, _hole;
        private Image[] _blacks;
        private Volume _volume;
        private bool _shown, _volumeFailed;

        public ConeVision(MelonLoader.MelonLogger.Instance log) { _log = log; }

        // radius: 보이는 원의 반지름(화면 높이 대비), darkness: 바깥 가림 정도(1 = 완전히 검게)
        public void Tick(bool on, float radius, float darkness)
        {
            if (!on)
            {
                if (_shown) Hide();
                return;
            }
            // 게임 알림 HUD 밑에 붙였는데 HUD가 사라졌거나(씬 전환), 처음에 HUD를 못 찾았는데 지금 생겼으면 다시 만든다.
            if (_root == null || (_hosted && _hostCanvas == null) || (!_hosted && Time.unscaledTime >= _nextHostCheck && FindNoticeCanvas() != null))
            {
                _nextHostCheck = Time.unscaledTime + 2f;
                if (_root != null) Object.Destroy(_root);
                Build();
                _shown = false;
            }
            if (!_shown) { _root.SetActive(true); _shown = true; }
            if (_hosted) KeepBehindNotice();

            // 캔버스 단위로 계산한다 (게임 HUD 캔버스는 CanvasScaler로 크기가 바뀌므로 Screen.height를 쓰면 안 된다).
            var rt = _root.GetComponent<RectTransform>();
            float h = rt != null && rt.rect.height > 1f ? rt.rect.height : Screen.height;
            float r = h * Mathf.Clamp(radius, 0.01f, 0.5f);
            Layout(r);
            var c = new Color(0f, 0f, 0f, Mathf.Clamp01(darkness));
            foreach (var img in _blacks) img.color = c;
            _hole.GetComponent<RawImage>().color = new Color(1f, 1f, 1f, Mathf.Clamp01(darkness));

            EnsureVolume();
            if (_volume != null) { _volume.enabled = true; _volume.weight = 1f; }
        }

        // 가리개를 알림 바로 앞 형제로 둔다 (uGUI는 형제 순서대로 그리므로 알림이 가리개 위에 그려진다).
        // 알림 HUD가 캔버스 자체에 붙어 있으면 맨 앞(0번)에 둔다.
        private void KeepBehindNotice()
        {
            var t = _root.transform;
            if (_noticeBranch == null) { if (t.GetSiblingIndex() != 0) t.SetSiblingIndex(0); return; }
            int target = _noticeBranch.GetSiblingIndex();
            int mine = t.GetSiblingIndex();
            if (mine != target - 1) t.SetSiblingIndex(mine < target ? target - 1 : target);
        }

        private void Hide()
        {
            _shown = false;
            if (_root != null) _root.SetActive(false);
            if (_volume != null) _volume.enabled = false;
        }

        // 후원 알림은 게임의 SystemNoticeHUD(uGUI)로 뜬다. 가리개를 그 HUD가 있는 캔버스 안, 알림 바로 뒤에 넣으면
        // 화면은 가려지고 알림(과 그 뒤에 그려지는 HUD)은 가리개 위에 보인다.
        // HUD를 못 찾으면 별도 캔버스를 맨 위에 띄운다 (이때는 알림도 가려진다).
        private bool _hosted;
        private Canvas _hostCanvas;
        private Transform _noticeBranch; // 알림 HUD의 조상 중 캔버스 바로 밑 자식
        private float _nextHostCheck;

        private static SystemNoticeHUD FindNotice() => Object.FindFirstObjectByType<SystemNoticeHUD>();
        private static Canvas FindNoticeCanvas()
        {
            var hud = FindNotice();
            var c = hud != null ? hud.GetComponentInParent<Canvas>() : null;
            return c != null ? c.rootCanvas : null;
        }

        private void Build()
        {
            var hud = FindNotice();
            var host = FindNoticeCanvas();
            _root = new GameObject("PotatoDonation_ConeVision");
            if (host != null)
            {
                _hosted = true;
                _hostCanvas = host;
                var rt = _root.AddComponent<RectTransform>();
                rt.SetParent(host.transform, false);
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
                _noticeBranch = hud.transform;
                while (_noticeBranch.parent != null && _noticeBranch.parent != host.transform) _noticeBranch = _noticeBranch.parent;
                if (_noticeBranch.parent != host.transform) _noticeBranch = null;
            }
            else
            {
                _hosted = false;
                _hostCanvas = null;
                Object.DontDestroyOnLoad(_root);
                var canvas = _root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 30000; // 게임 HUD보다 위
                _root.AddComponent<CanvasScaler>(); // 기본값(ConstantPixelSize, 배율 1) → 캔버스 단위 = 픽셀
            }

            _top = MakeBlack("Top"); _bottom = MakeBlack("Bottom"); _left = MakeBlack("Left"); _right = MakeBlack("Right");
            _blacks = new[] { _top.GetComponent<Image>(), _bottom.GetComponent<Image>(), _left.GetComponent<Image>(), _right.GetComponent<Image>() };

            var holeGo = new GameObject("Hole");
            holeGo.transform.SetParent(_root.transform, false);
            var raw = holeGo.AddComponent<RawImage>();
            raw.texture = MakeHoleTexture();
            raw.raycastTarget = false;
            _hole = holeGo.GetComponent<RectTransform>();
            _hole.anchorMin = _hole.anchorMax = _hole.pivot = new Vector2(0.5f, 0.5f);
            _root.SetActive(false);
        }

        private RectTransform MakeBlack(string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform, false);
            var img = go.AddComponent<Image>(); // 스프라이트가 없으면 단색 사각형
            img.color = Color.black;
            img.raycastTarget = false;
            return go.GetComponent<RectTransform>();
        }

        // 가운데 원(지름 2r)을 비우고 나머지를 네 장으로 덮는다. 원 둘레의 모서리는 Hole 텍스처가 덮는다.
        private void Layout(float r)
        {
            Set(_top, new Vector2(0f, 0.5f), new Vector2(1f, 1f), new Vector2(0f, r), Vector2.zero);
            Set(_bottom, new Vector2(0f, 0f), new Vector2(1f, 0.5f), Vector2.zero, new Vector2(0f, -r));
            Set(_left, new Vector2(0f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -r), new Vector2(-r, r));
            Set(_right, new Vector2(0.5f, 0.5f), new Vector2(1f, 0.5f), new Vector2(r, -r), new Vector2(0f, r));
            _hole.anchoredPosition = Vector2.zero;
            _hole.sizeDelta = new Vector2(2f * r, 2f * r);
        }

        private static void Set(RectTransform t, Vector2 aMin, Vector2 aMax, Vector2 oMin, Vector2 oMax)
        {
            t.anchorMin = aMin; t.anchorMax = aMax; t.offsetMin = oMin; t.offsetMax = oMax;
        }

        // 가운데는 투명, 바깥 모서리는 검정. 둘레는 살짝 부드럽게.
        private static Texture2D MakeHoleTexture()
        {
            const int n = 128;
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    float dx = (x + 0.5f) / n * 2f - 1f, dy = (y + 0.5f) / n * 2f - 1f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.8f, 1f, d));
                    tex.SetPixel(x, y, new Color(0f, 0f, 0f, a));
                }
            tex.Apply();
            return tex;
        }

        // 흑백: URP 전역 Volume. 카메라의 Volume 레이어 마스크에 걸리도록 게임에 있는 Volume과 같은 레이어에 둔다.
        private void EnsureVolume()
        {
            if (_volume != null || _volumeFailed) return;
            try
            {
                var go = new GameObject("PotatoDonation_Grayscale");
                Object.DontDestroyOnLoad(go);
                var existing = Object.FindFirstObjectByType<Volume>();
                if (existing != null) go.layer = existing.gameObject.layer;
                var vol = go.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 1000f;
                var profile = ScriptableObject.CreateInstance<VolumeProfile>();
                profile.hideFlags = HideFlags.DontUnloadUnusedAsset;
                var ca = profile.Add<ColorAdjustments>(true);
                ca.saturation.Override(-100f);
                vol.sharedProfile = profile;
                _volume = vol;
            }
            catch (Exception e)
            {
                _volumeFailed = true; // 흑백만 빠지고 가리기는 계속 동작한다
                _log.Warning($"흑백 효과를 만들지 못했습니다: {e.Message}");
            }
        }
    }
}
