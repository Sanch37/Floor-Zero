using Godot;

namespace TrainingGround;

internal static partial class Behaviors
{
    private sealed partial class PreviewPlayer
    {
        private Node? _watchActor, _watchVisuals;
        private Node2D? _watchBody;
        private ulong _retryAt;
        private int _retries;

        private void DiscoverActions()
        {
            StopDiscovery();
            _actions = Clips(Actor);
            _page = 0;
            // A valid initial list can still belong to the original model.
            // Recheck once after setup, then back off if the rig is not ready.
            _retries = 0;
            _retryAt = Time.GetTicksMsec() + 250;
        }

        private void StopDiscovery()
        {
            if (GodotObject.IsInstanceValid(_watchActor)) _watchActor!.ChildOrderChanged -= ModelChanged;
            if (GodotObject.IsInstanceValid(_watchVisuals)) _watchVisuals!.ChildOrderChanged -= ModelChanged;
            if (GodotObject.IsInstanceValid(_watchBody))
            {
                _watchBody!.VisibilityChanged -= ModelChanged;
                if (_watchBody is AnimatedSprite2D sheet) sheet.SpriteFramesChanged -= ModelChanged;
            }
            _watchActor = _watchVisuals = _watchBody = null;
            _retryAt = 0;
        }

        private void WatchModel()
        {
            _watchActor = Actor;
            _watchActor.ChildOrderChanged += ModelChanged;
            if (Actor.Visuals is { } visuals && GodotObject.IsInstanceValid(visuals))
            {
                _watchVisuals = visuals;
                visuals.ChildOrderChanged += ModelChanged;
            }
            if (PreviewBody(Actor) is { } body && GodotObject.IsInstanceValid(body))
            {
                _watchBody = body;
                body.VisibilityChanged += ModelChanged;
                if (body is AnimatedSprite2D sheet) sheet.SpriteFramesChanged += ModelChanged;
            }
        }

        private void ModelChanged()
        {
            // A provider can remove and add several nodes in the same frame.
            // Keep the earliest due time so repeated events cannot starve it.
            if (_track != null || _finishedDeath != null) return;
            _retries = 0;
            var due = Time.GetTicksMsec() + 150;
            if (_retryAt == 0 || due < _retryAt) _retryAt = due;
        }

        private void RefreshActionsIfNeeded()
        {
            // Paused, terminal and reviewable death poses own their current
            // clip slots. Never probe a preview copy or change its transport.
            if (_track != null || _finishedDeath != null) return;
            if (_watchActor == null) WatchModel();
            if (_retryAt == 0 || Time.GetTicksMsec() < _retryAt) return;
            if (!ReferenceEquals(_watchVisuals, Actor.Visuals) || !ReferenceEquals(_watchBody, PreviewBody(Actor)))
            {
                StopDiscovery();
                WatchModel();
            }
            var before = _actions;
            // Always replace factories, even when a new rig reuses all names.
            _actions = Clips(Actor);
            _retryAt = _actions.Length == 0 && _retries < 4
                ? Time.GetTicksMsec() + (350UL << _retries++) : 0;
            if (before.Length == _actions.Length)
            {
                int i = 0;
                while (i < before.Length && before[i].Id == _actions[i].Id &&
                    before[i].Title == _actions[i].Title && before[i].Kind == _actions[i].Kind) i++;
                if (i == before.Length) return;
            }
            _page = 0;
            Render();
        }
    }
}
