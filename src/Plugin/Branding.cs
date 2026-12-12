using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace StageTourEnhanced
{
    /// "ENHANCED" under the game's STAGE TOUR logo (in the logo's own gold, brushed and rusted look),
    /// and a faint version tag in the top-right corner outside songs.
    internal static class Branding
    {
        private const string ChildName = "STE_Enhanced";
        // Where TOUR sits in the whole logo: ENHANCED is centred under it at about its width.
        private const float WidthOfLogo = 0.55f, CentreOffset = -0.023f, GapBelow = 0.01f;

        private static Sprite _sprite;
        private static float _aspect = 0.157f, _next;
        private static bool _loggedImages;
        private static GameObject _versionRoot;

        public static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.75f;
            try
            {
                bool song = GameScene.InSong;
                VersionTag(!song);
                if (!song) DecorateLogos();
            }
            catch (Exception e) { Plugin.L.LogWarning("Branding: " + e.Message); _next = Time.unscaledTime + 10f; }
        }

        private static void DecorateLogos()
        {
            List<string> big = null;
            foreach (var img in UnityEngine.Object.FindObjectsOfType<Image>())
            {
                if (img == null || !img.isActiveAndEnabled) continue;
                var r = img.rectTransform.rect;
                var name = ((img.sprite != null ? img.sprite.name : "") + "|" + img.gameObject.name).ToLowerInvariant();
                if (!_loggedImages && r.width > 400) (big ??= new List<string>()).Add($"{name} {r.width:0}x{r.height:0}");
                if (!name.Contains("logo") || r.width < 300 || r.width > 2000) continue;
                if (name.Contains("redoctane") || name.Contains("gibson") || name.Contains("unity") || name.Contains("fmod")
                    || name.Contains("partner") || name.Contains("esrb") || name.Contains("pegi")) continue;
                if (img.transform.Find(ChildName) != null) continue;
                Attach(img, r);
            }
            if (!_loggedImages && big != null)
            {
                _loggedImages = true;
                Plugin.L.LogInfo("Branding: large menu images: " + string.Join(", ", big));
            }
        }

        private static void Attach(Image logo, Rect r)
        {
            var sprite = Sprite();
            if (sprite == null) return;
            var go = new GameObject(ChildName);
            go.transform.SetParent(logo.transform, false);
            var im = go.AddComponent<Image>();
            im.sprite = sprite; im.preserveAspect = true; im.raycastTarget = false;
            var rt = im.rectTransform;
            rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
            rt.pivot = new Vector2(0.5f, 1f);
            float w = r.width * WidthOfLogo;
            rt.sizeDelta = new Vector2(w, w * _aspect);
            rt.anchoredPosition = new Vector2(r.width * CentreOffset, -r.height * GapBelow);
            Plugin.L.LogInfo($"Branding: ENHANCED added under '{logo.gameObject.name}' ({r.width:0}x{r.height:0})");
        }

        private static Sprite Sprite()
        {
            if (_sprite != null) return _sprite;
            using var res = typeof(Branding).Assembly.GetManifestResourceStream("enhanced.png");
            if (res == null) return null;
            var data = new byte[res.Length];
            for (int off = 0, n; off < data.Length && (n = res.Read(data, off, data.Length - off)) > 0; off += n) { }
            var tex = new Texture2D(2, 2);
            if (!ImageLoader.Load(tex, data)) return null;
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            UnityEngine.Object.DontDestroyOnLoad(tex);
            _aspect = tex.height / (float)tex.width;
            _sprite = UnityEngine.Sprite.Create(tex, new Rect(0, 0, tex.width, tex.height), new Vector2(0.5f, 0.5f), 100f);
            _sprite.hideFlags = HideFlags.DontUnloadUnusedAsset;
            UnityEngine.Object.DontDestroyOnLoad(_sprite);
            return _sprite;
        }

        private static void VersionTag(bool show)
        {
            if (_versionRoot == null)
            {
                if (!show) return;
                TMPro.TMP_FontAsset font = null;
                foreach (var t in UnityEngine.Object.FindObjectsOfType<TMPro.TextMeshProUGUI>()) if (t != null && t.font != null) { font = t.font; break; }
                if (font == null) return;
                _versionRoot = new GameObject("STE Version");
                UnityEngine.Object.DontDestroyOnLoad(_versionRoot);
                var canvas = _versionRoot.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 29000;
                var scaler = _versionRoot.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080); scaler.matchWidthOrHeight = 1f;
                var tGo = new GameObject("Text"); tGo.transform.SetParent(_versionRoot.transform, false);
                var text = tGo.AddComponent<TMPro.TextMeshProUGUI>();
                text.font = font; text.fontSize = 15; text.raycastTarget = false;
                text.alignment = TMPro.TextAlignmentOptions.TopRight;
                text.color = new Color(1f, 1f, 1f, 0.28f);
                text.text = "Stage Tour Enhanced v" + Plugin.VERSION;
                var rt = text.rectTransform;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
                rt.anchoredPosition = new Vector2(-14, -10); rt.sizeDelta = new Vector2(400, 30);
            }
            if (_versionRoot.activeSelf != show) _versionRoot.SetActive(show);
        }
    }
}
