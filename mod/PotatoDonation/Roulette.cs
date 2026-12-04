using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;

namespace PotatoDonation
{
    // ── 랜덤 룰렛 연출 ──────────────────────────────────────────────────
    // 서버가 roulette 보상(rewards[i].roulette = { labels, index, spinSeconds })을 보내면
    // 화면 가운데에 세로 룰렛을 spinSeconds초 돌리다가 index 칸에서 멈추고, 1.5초 보여 준 뒤 효과를 적용한다.
    // 당첨은 서버가 이미 정했다. 여기서는 연출만 한다.
    // 룰렛이 도는 동안 다음 후원은 기다린다 (Mod.OnUpdate).
    internal sealed class Roulette
    {
        private const float Hold = 1.5f;      // 멈춘 뒤 결과를 보여 주는 시간
        private const float RowH = 54f;       // 한 칸 높이
        private const int Visible = 5;        // 보이는 칸 수 (가운데가 당첨선)

        private JsonElement _job;
        private string[] _labels;
        private int _index;
        private float _spin, _startedAt, _totalSteps;
        private GUIStyle _row, _title;

        public bool Busy { get; private set; }
        public string Winner => _labels != null ? _labels[_index] : null;
        public string Title { get; private set; } = "랜덤 룰렛";
        // 멈추고 결과를 보여 주는 시간까지 끝났다.
        public bool Done => Busy && Time.unscaledTime - _startedAt >= _spin + Hold;

        // 룰렛 보상이 있으면 (labels, index, spinSeconds)를 꺼낸다.
        public static bool TryRead(JsonElement job, out string[] labels, out int index, out float spin, out string title)
        {
            labels = null; index = 0; spin = 6f; title = "랜덤 룰렛";
            if (!job.TryGetProperty("rewards", out var rs) || rs.ValueKind != JsonValueKind.Array) return false;
            foreach (var r in rs.EnumerateArray())
            {
                if (!r.TryGetProperty("roulette", out var ro) || ro.ValueKind != JsonValueKind.Object) continue;
                if (!ro.TryGetProperty("labels", out var ls) || ls.ValueKind != JsonValueKind.Array) continue;
                var list = new List<string>();
                foreach (var l in ls.EnumerateArray()) list.Add(l.GetString() ?? "?");
                if (list.Count == 0) continue;
                index = ro.TryGetProperty("index", out var ix) && ix.TryGetInt32(out int i) ? Math.Clamp(i, 0, list.Count - 1) : 0;
                spin = ro.TryGetProperty("spinSeconds", out var ss) && ss.TryGetDouble(out double s) ? Mathf.Clamp((float)s, 2f, 15f) : 6f;
                if (ro.TryGetProperty("title", out var tt) && tt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(tt.GetString())) title = tt.GetString();
                labels = list.ToArray();
                return true;
            }
            return false;
        }

        public bool TryStart(JsonElement job)
        {
            if (!TryRead(job, out var labels, out var index, out var spin, out var title)) return false;
            _labels = labels; _index = index; _spin = spin; Title = title;
            _job = job;
            _startedAt = Time.unscaledTime;
            // 최소 3바퀴 돌고 당첨 칸에서 멈춘다.
            int n = _labels.Length;
            int laps = Math.Max(3, Mathf.CeilToInt(30f / n));
            _totalSteps = laps * n + _index;
            Busy = true;
            return true;
        }

        public JsonElement Take() { Busy = false; return _job; }

        public void OnGUI()
        {
            if (!Busy || _labels == null) return;
            _row ??= new GUIStyle(GUI.skin.label) { fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false, clipping = TextClipping.Clip };
            _title ??= new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false };

            float t = Time.unscaledTime - _startedAt;
            float k = Mathf.Clamp01(t / _spin);
            // 처음엔 빠르게, 끝으로 갈수록 천천히 (ease-out quart)
            float pos = _totalSteps * (1f - Mathf.Pow(1f - k, 4f));
            bool stopped = k >= 1f;
            int n = _labels.Length;

            const float w = 380f;
            float h = RowH * Visible;
            float x = (Screen.width - w) / 2f, y = Screen.height * 0.22f;
            var old = GUI.color;

            // 제목
            GUI.color = new Color(0f, 0f, 0f, 0.8f);
            GUI.DrawTexture(new Rect(x, y - 44f, w, 40f), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 0.85f, 0.3f);
            GUI.Label(new Rect(x, y - 44f, w, 40f), stopped ? $"{Title} 결과!" : Title, _title);

            // 몸통
            GUI.color = new Color(0f, 0f, 0f, 0.8f);
            GUI.DrawTexture(new Rect(x, y, w, h), Texture2D.whiteTexture);

            // 당첨선 (가운데 칸). 멈추면 깜빡인다.
            float mid = y + RowH * (Visible / 2);
            bool flash = stopped && Mathf.Repeat(t - _spin, 0.3f) < 0.15f;
            GUI.color = flash ? new Color(1f, 0.85f, 0.3f, 0.55f) : new Color(1f, 0.85f, 0.3f, 0.25f);
            GUI.DrawTexture(new Rect(x, mid, w, RowH), Texture2D.whiteTexture);
            GUI.color = new Color(1f, 0.85f, 0.3f, 1f);
            GUI.DrawTexture(new Rect(x, mid, w, 3f), Texture2D.whiteTexture);
            GUI.DrawTexture(new Rect(x, mid + RowH - 3f, w, 3f), Texture2D.whiteTexture);
            // 양옆 화살표
            GUI.Label(new Rect(x - 40f, mid, 36f, RowH), ">>", _row);
            GUI.Label(new Rect(x + w + 4f, mid, 36f, RowH), "<<", _row);

            // 칸들: pos가 가운데 칸 번호. 위에서 아래로 흘러내린다.
            int center = Mathf.FloorToInt(pos);
            float frac = pos - center;
            GUI.BeginGroup(new Rect(x, y, w, h));
            for (int d = -(Visible / 2) - 1; d <= Visible / 2 + 1; d++)
            {
                int item = ((center - d) % n + n) % n;
                float rowY = RowH * (Visible / 2 + d) + frac * RowH;
                float dist = Mathf.Abs(rowY - RowH * (Visible / 2)) / (RowH * (Visible / 2 + 1));
                float a = Mathf.Clamp01(1f - dist * 0.85f);
                bool win = stopped && d == 0;
                GUI.color = win ? new Color(1f, 0.95f, 0.5f, 1f) : new Color(1f, 1f, 1f, a);
                _row.fontSize = win ? 34 : (d == 0 ? 30 : 24);
                GUI.Label(new Rect(8f, rowY, w - 16f, RowH), _labels[item], _row);
            }
            GUI.EndGroup();
            _row.fontSize = 30;
            GUI.color = old;
        }
    }
}
