using System;
using UnityEngine;

namespace StageTourEnhanced
{
    public class Watcher : MonoBehaviour
    {
        public Watcher(IntPtr ptr) : base(ptr) { }

        private float _next;
        private bool _sentryChecked;

        private void Update()
        {
            ApiGuard.Tick(); Keybinds.PollCapture(); CoopNet.Tick(); Audio.AudioOptions.Tick(); Display.FocusTick(); Display.Tick(); DisconnectGuard.Tick(); TourSync.Tick(); TourSync.ImportTick(); OnlineTour.Tick(); MemberTourUi.Tick(); TourVote.Tick(); VoteHud.Tick(); LocalCoopTour.Tick(); Battle.Tick(); BattleSetup.Tick(); CoopDesires.Tick(); Branding.Tick(); TourHud.Tick();
           
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 2f;

            if (!_sentryChecked && Time.unscaledTime > 5f)
            {
                _sentryChecked = true;
                SentryBlock.CloseIfRunning();
            }
            Ownership.Poll();
        }
    }
}
