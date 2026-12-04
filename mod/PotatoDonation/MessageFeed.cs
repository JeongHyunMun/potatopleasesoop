using System.Collections.Generic;
using Il2CppPotatoPeeler;
using UnityEngine;

namespace PotatoDonation
{
    // 화면 알림 줄 세우기.
    // 게임 알림(SystemNoticeHUD)은 들어온 순서대로 하나씩 5초씩 보여 주기 때문에, 후원이 몰리면 알림이 몇 분씩 밀린다.
    // 그래서 이 모드가 직접 순서를 관리한다.
    // - 한 번에 알림 하나만 게임에 넘긴다.
    // - 기다리는 알림은 최대 MaxWaiting개. 넘치면 가장 오래된 알림부터 버린다(로그에는 남음). 실패·경고 알림은 끝까지 남긴다.
    // - 기다리는 알림이 있으면 지금 알림은 짧게 보여 주고 바로 다음으로 넘어간다.
    // 효과는 알림과 상관없이 후원이 들어온 즉시 적용된다. 이 줄은 화면 문구만 다룬다.
    public class MessageFeed
    {
        private const int MaxWaiting = 3;
        private const float NormalSeconds = 4f; // 기다리는 알림이 없을 때
        private const float BusySeconds = 2f;   // 뒤에 알림이 기다릴 때 (최소 노출 시간)

        private struct Item { public string Text; public string LogText; public bool Warn; }
        private readonly LinkedList<Item> _waiting = new LinkedList<Item>();
        private readonly MelonLoader.MelonLogger.Instance _log;
        private float _shownAt = -999f, _shownFor;
        private bool _showing;
        private string _lastText;

        public MessageFeed(MelonLoader.MelonLogger.Instance log) { _log = log; }

        // logText: 로그 파일에 남길 문구. 후원 알림처럼 후원자 닉네임이 들어간 문구는 닉네임을 뺀 문구를 넘긴다
        //          (MelonLoader 로그는 디스크에 저장되므로 후원자 닉네임을 남기지 않는다). null이면 text를 그대로 남긴다.
        public void Post(string text, bool warn, string logText = null)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            logText = (logText ?? text).Replace("\n", " / ");
            _log.Msg($"[알림] {logText}");
            _waiting.AddLast(new Item { Text = text, LogText = logText, Warn = warn });
            while (_waiting.Count > MaxWaiting)
            {
                // 가장 오래된 일반 알림부터 버린다. 모두 경고면 가장 오래된 것을 버린다.
                var drop = _waiting.First;
                for (var n = _waiting.First; n != null; n = n.Next) if (!n.Value.Warn) { drop = n; break; }
                _log.Msg($"[알림 생략] {drop.Value.LogText}");
                _waiting.Remove(drop);
            }
        }

        public void Tick()
        {
            if (_waiting.Count == 0) return;
            float now = Time.unscaledTime;
            if (_showing)
            {
                float minimum = _waiting.Count > 0 ? BusySeconds : _shownFor;
                if (now - _shownAt < minimum) return;
            }
            var item = _waiting.First.Value;
            _waiting.RemoveFirst();
            _shownFor = _waiting.Count > 0 ? BusySeconds : NormalSeconds;
            Show(item, _shownFor);
            _shownAt = now;
            _showing = true;
        }

        private void Show(Item item, float seconds)
        {
            try
            {
                // 채널을 지정하면 같은 채널의 이전 알림을 게임 쪽 줄에서 지우고 이것으로 바꾼다 (SystemNoticeHUD.DropQueued).
                // 게임 HUD는 지금 떠 있는 알림과 글자가 같으면 새 알림을 띄우지 않고 시간만 늘린다.
                // 같은 후원이 연달아 와도 두 번째가 보이게, 직전 문구와 같으면 끝에 보이지 않는 공백을 붙인다.
                string text = item.Text == _lastText ? item.Text + "\u200B" : item.Text;
                _lastText = text;
                UIEventBus.Publish(new SystemNoticeEvent(text, item.Warn ? SystemNoticeType.Warning : SystemNoticeType.Info, seconds, "soop-donation"));
            }
            catch (System.Exception e)
            {
                _log.Warning($"게임 내 알림 표시 실패({e.GetType().Name}): {item.LogText}");
            }
        }
    }
}

