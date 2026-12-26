using System;
using System.Globalization;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Nodes.Combat;
using static TrainingGround.ArenaUi;

namespace TrainingGround;

internal static partial class Behaviors
{
    private sealed class PreviewPlayer
    {
        private const int Width = 1300, Height = 210, Slots = 6;
        private static readonly double[] Rates = [.1, .25, .5, 1, 2];
        private readonly NCreature[] _actors;
        private readonly Panel _bar;
        private readonly Label _name, _time, _message;
        private readonly Button _play, _repeat, _back, _next, _replay, _prevPage, _nextPage;
        private readonly Button _visuals, _sound;
        private readonly PreviewEffects _effects = new();
        private readonly Button[] _rates = new Button[Rates.Length];
        private readonly Button[] _clips = new Button[Slots];
        private readonly HSlider _slider;
        private PreviewClip[] _actions = [];
        private int _index, _page;
        private PreviewTrack? _track;
        private Window? _window;
        private (int Slot, PreviewClock Clock)? _finishedDeath;
        private int _deathSlot = -1;
        private ulong _lastTick;
        private ulong _retryAt;
        private int _retries;
        private double _rate;
        private bool _loop;
        private NCreature Actor => _actors[_index];
        private PreviewClock? Clock => _track?.Clock ?? _finishedDeath?.Clock;

        // A transparent input surface keeps mouse clicks out of combat. Only
        // the transport itself draws a background, over the hand at the bottom.
        internal Control Surface { get; } = new()
        {
            Name = "TrainingPreview", MouseFilter = Control.MouseFilterEnum.Stop,
            MouseForcePassScrollEvents = false
        };

        internal PreviewPlayer(NCreature[] actors)
        {
            _actors = actors;
            _rate = TrainingPreferences.PreviewRate;
            _effects.Sound = TrainingPreferences.PreviewSound;
            _effects.Visuals = TrainingPreferences.PreviewVisuals;
            _bar = Place(Surface, new Panel { MouseFilter = Control.MouseFilterEnum.Stop }, 0, 0, Width, Height);
            _bar.AddThemeStyleboxOverride("panel", ArenaStyle.Panel());
            Surface.Resized += Layout;
            Text(_bar, Lang.Text("动作预览"), 24, 14, 124, 50, 25, Gold);
            Arrow(142, 18, -1, () => Select(_index - 1)).Disabled = actors.Length < 2;
            _name = Text(_bar, "", 188, 14, 202, 50, 20, Cream);
            _name.HorizontalAlignment = HorizontalAlignment.Center;
            Arrow(392, 18, 1, () => Select(_index + 1)).Disabled = actors.Length < 2;
            for (int i = 0; i < Rates.Length; ++i)
            {
                double rate = Rates[i];
                var label = rate.ToString("0.##", CultureInfo.InvariantCulture) + "×";
                _rates[i] = ActionButton(_bar, label, 452 + 68 * i, 18, 64, 43, () =>
                {
                    TrainingPreferences.PreviewRate = _rate = rate;
                    if (Clock is { } clock)
                    {
                        clock.Rate = rate;
                        _effects.SyncAudio(clock);
                    }
                    Render();
                });
                _rates[i].AddThemeFontSizeOverride("font_size", 17);
            }
            _visuals = ActionButton(_bar, "", 804, 18, 94, 43, () =>
            {
                TrainingPreferences.PreviewVisuals = _effects.Visuals = !_effects.Visuals;
                if (!_effects.Visuals) _effects.Clear();
                Render();
            });
            _sound = ActionButton(_bar, "", 904, 18, 94, 43, () =>
            {
                TrainingPreferences.PreviewSound = _effects.Sound = !_effects.Sound;
                if (!_effects.Sound) _effects.StopAudio();
                Render();
            });
            _visuals.TooltipText = Lang.Text("切换预览附加的命中、施法和防御特效，保留模型自带的动画");
            _sound.TooltipText = Lang.Text("预览音效跟随动作暂停和变速，音高随倍速变化。拖动进度时静音。");
            var hide = ActionButton(_bar, Lang.Text("纯净 ") + Presentation.HideKey, 1006, 18, 120, 43, Presentation.HideUi);
            hide.TooltipText = Lang.Text("纯净展示会隐藏界面、鼠标和战斗提示。仍可用空格、方向键和 Home 控制动作，再按快捷键或 Esc 恢复");
            ActionButton(_bar, Lang.Text("返回战斗"), 1136, 18, 140, 43, ClosePanel);
            _prevPage = Arrow(24, 79, -1, () => { _page--; RenderClips(); });
            _nextPage = Arrow(1233, 79, 1, () => { _page++; RenderClips(); });
            for (int i = 0; i < Slots; ++i)
            {
                int slot = i;
                _clips[i] = ActionButton(_bar, "", 78 + 192 * i, 77, 184, 47,
                    () => Start(_page * Slots + slot));
                _clips[i].ClipText = true;
                _clips[i].TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            }
            _message = Text(_bar, "", 82, 77, 1136, 47, 21, Muted);
            _message.HorizontalAlignment = HorizontalAlignment.Center;
            _play = ActionButton(_bar, Lang.Text("播放"), 24, 145, 91, 46, Toggle, true);
            _play.TooltipText = Lang.Text("空格键暂停或继续播放");
            _replay = ActionButton(_bar, Lang.Text("重播"), 120, 145, 83, 46, Replay);
            _replay.TooltipText = Lang.Text("从头播放当前动作（Home）");
            _repeat = ActionButton(_bar, "", 208, 145, 108, 46, Repeat);
            _back = Arrow(330, 146, -1, () => Step(-1));
            _next = Arrow(1033, 146, 1, () => Step(1));
            _back.TooltipText = Lang.Text("上一帧（左方向键）");
            _next.TooltipText = Lang.Text("下一帧（右方向键）");
            _time = Text(_bar, "", 1082, 143, 195, 50, 19, Cream);
            _time.HorizontalAlignment = HorizontalAlignment.Center;
            _slider = Place(_bar, new HSlider
            {
                Name = "PreviewPosition", MinValue = 0, MaxValue = 1, Step = 0, Scrollable = false,
                FocusMode = Control.FocusModeEnum.None, MouseDefaultCursorShape = Control.CursorShape.PointingHand,
                TooltipText = Lang.Text("拖动定位并暂停，空格继续")
            }, 386, 145, 636, 46);
            foreach (string part in new[] { "slider", "grabber_area", "grabber_area_highlight" })
            {
                var style = Box(part == "slider" ? "0b141d" : "dcb550", "896a32", 5);
                style.SetContentMarginAll(5);
                _slider.AddThemeStyleboxOverride(part, style);
            }
            _slider.DragStarted += () => { if (Clock is { } c) Seek(c.Position); };
            _slider.ValueChanged += Seek;
            Select(0);
        }

        private Button Arrow(int x, int y, int direction, Action action)
        {
            var button = ActionButton(_bar, "", x, y, 43, 43, action);
            button.AddChild(new Line2D
            {
                Width = 3.5f, DefaultColor = Gold, Antialiased = true, Position = new Vector2(21, 21),
                Points = [new(-5 * direction, -9), new(5 * direction, 0), new(-5 * direction, 9)]
            });
            return button;
        }

        internal void Layout()
        {
            float scale = Math.Clamp(Math.Min((Surface.Size.X - 20) / Width, Surface.Size.Y * .24f / Height), .1f, 1f);
            _bar.Scale = Vector2.One * scale;
            _bar.Position = new Vector2((Surface.Size.X - Width * scale) / 2f, Surface.Size.Y - (Height + 9) * scale);
        }

        // Only a transition away from this window pauses the preview. A window
        // initially opened in the background may never acquire focus at all.
        internal void WatchFocus()
        {
            _window = Surface.GetWindow();
            if (_window != null) _window.FocusExited += PauseOnFocusLoss;
        }

        private void PauseOnFocusLoss()
        {
            if (_track?.Clock is not { Playing: true } || !Surface.IsInsideTree()) return;
            Toggle();
        }

        internal void Close()
        {
            if (GodotObject.IsInstanceValid(_window)) _window!.FocusExited -= PauseOnFocusLoss;
            _window = null;
            Stop();
        }

        private void Select(int index)
        {
            Stop();
            _index = (index + _actors.Length) % _actors.Length;
            _page = 0;
            if (!Live(Actor)) { ClosePanel(); return; }
            var entity = Actor.Entity;
            string name = entity.Player is { } player ? SelectionUi.NameOf(player.Character) :
                entity.Monster is { } monster ? SelectionUi.NameOf(monster) : Lang.Text("伙伴");
            _name.Text = $"{_index + 1}/{_actors.Length}　{name}";
            _actions = Clips(Actor);
            _retries = 0;
            _retryAt = Time.GetTicksMsec() + 250;
            Render();
        }

        private static void Highlight(Button button, bool active)
        {
            if (active)
            {
                button.AddThemeStyleboxOverride("normal", Box("245954", "e2bc58", 10, 2));
                button.AddThemeColorOverride("font_color", Gold);
            }
            else
            {
                button.AddThemeStyleboxOverride("normal", ArenaStyle.ButtonFace(false));
                button.AddThemeColorOverride("font_color", Cream);
            }
        }

        private void RenderClips()
        {
            _page = Math.Clamp(_page, 0, Math.Max(0, (_actions.Length - 1) / Slots));
            _prevPage.Visible = _page > 0;
            _nextPage.Visible = (_page + 1) * Slots < _actions.Length;
            _message.Text = _actions.Length == 0 ? Lang.Text("当前外观没有可单独预览的动作") : "";
            for (int i = 0; i < Slots; i++)
            {
                int k = _page * Slots + i;
                var b = _clips[i];
                b.Visible = k < _actions.Length;
                if (!b.Visible) continue;
                var item = _actions[k];
                int number = _actions.Take(k + 1).Count(a => a.Title == item.Title);
                b.Text = _actions.Count(a => a.Title == item.Title) > 1 ? $"{item.Title} {number}" : item.Title;
                b.TooltipText = item.Kind == Motion.Death
                    ? Lang.Fmt($"{item.Id}\n单次播放，结束后自动恢复待机。可拖动进度查看最后一帧。") : item.Id;
                Highlight(b, item.Id == _track?.Clip || _finishedDeath?.Slot == k);
            }
        }

        private void Render()
        {
            RenderClips();
            for (int i = 0; i < _rates.Length; ++i) Highlight(_rates[i], Rates[i] == _rate);
            bool once = _deathSlot >= 0 || _finishedDeath != null;
            _repeat.Disabled = once;
            _repeat.Text = once ? Lang.Text("单次播放") : _loop ? Lang.Text("循环 开") : Lang.Text("循环 关");
            Highlight(_repeat, !once && _loop);
            _visuals.Text = _effects.Visuals ? Lang.Text("特效 开") : Lang.Text("特效 关");
            _sound.Text = _effects.Sound ? Lang.Text("音效 开") : Lang.Text("音效 关");
            Highlight(_visuals, _effects.Visuals);
            Highlight(_sound, _effects.Sound);
            _back.Disabled = _next.Disabled = _play.Disabled = _replay.Disabled = Clock == null;
            _slider.Editable = Clock != null;
            double duration = Clock?.Duration ?? 1;
            // Changing the maximum can emit ValueChanged and pause the next,
            // shorter clip at its end before the user has even touched the slider.
            if (_slider.MaxValue != duration)
            {
                _slider.SetValueNoSignal(0);
                _slider.MaxValue = duration;
            }
            Progress();
        }

        private (double Position, double Duration, bool Playing, string Language)? _lastProgress;

        private void Progress()
        {
            var c = Clock;
            var progress = (c?.Position ?? 0, c?.Duration ?? -1, c?.Playing == true, Lang.Code);
            if (_lastProgress == progress) return;
            _lastProgress = progress;
            _slider.SetValueNoSignal(c?.Position ?? 0);
            _play.Text = c?.Playing == true ? Lang.Text("暂停") : c == null || c.Position >= c.Duration ? Lang.Text("播放") : Lang.Text("继续");
            _time.Text = c == null ? Lang.Text("请选择动作") : Lang.Fmt($"{c.Position:0.000} / {c.Duration:0.000} 秒");
        }

        private void Start(int k)
        {
            if (k < 0 || k >= _actions.Length || !Live(Actor)) return;
            string clip = _actions[k].Id;
            if (clip == _track?.Clip) { Replay(); return; }
            Stop();
            try
            {
                _track = _actions[k].Create();
                _track.Start();
                _deathSlot = _actions[k].Kind == Motion.Death ? k : -1;
                _track.Clock.Rate = _rate;
                _track.Clock.Loop = _deathSlot < 0 && _loop;
                _effects.Prepare(Actor, _actors, _actions[k].Kind, _track);
                _lastTick = Time.GetTicksUsec();
            }
            catch (Exception e)
            {
                Stop();
                // An outfit may have changed its pose group since this list opened.
                _actions = Clips(Actor);
                Plugin.Log.Warn("未能开始动作预览 " + e.Message);
                Arena.Notify(Lang.Text("当前外观暂时无法播放这个动作，请等到待机后再试"));
            }
            Render();
        }

        private void Toggle()
        {
            if (Clock is { } c && c.Position >= c.Duration) { Replay(); return; }
            Clock?.Toggle();
            if (Clock != null) _effects.SyncAudio(Clock);
            _lastTick = Time.GetTicksUsec();
            Progress();
        }
        private void Replay()
        {
            if (_finishedDeath is { } ended) { Start(ended.Slot); return; }
            _effects.StopAudio();
            _effects.Clear();
            Clock?.Replay();
            _lastTick = Time.GetTicksUsec();
            Progress();
        }

        private void Review()
        {
            if (_finishedDeath is { } ended)
            {
                Start(ended.Slot);
                Clock?.Seek(ended.Clock.Duration);
            }
            _effects.Review();
        }

        private void Step(int direction) { Review(); _track?.Step(direction); Progress(); }
        private void Seek(double seconds) { Review(); Clock?.Seek(seconds); Progress(); }

        private void Repeat()
        {
            _loop = !_loop;
            if (Clock is { } c)
            {
                c.Loop = _loop;
                if (_loop && c.Position >= c.Duration) Replay();
            }
            Render();
        }

        internal bool KeyPress(InputEventKey key)
        {
            switch (key.Keycode)
            {
                case Key.Space: if (!key.Echo) Toggle(); return true;
                case Key.Home: if (!key.Echo) Replay(); return true;
                case Key.Left: Step(-1); return true;
                case Key.Right: Step(1); return true;
                default: return false;
            }
        }

        internal bool Update()
        {
            if (!Live(Actor) || !Surface.IsInsideTree()) return false;
            _bar.Visible = !Presentation.Hidden;
            // Skin Changer can attach the replacement after the first frame.
            // Only retry empty lists, and never rebuild a running preview.
            if (_actions.Length == 0 && _retries < 3 && Time.GetTicksMsec() >= _retryAt)
            {
                _retries++;
                _retryAt = Time.GetTicksMsec() + 400;
                _actions = Clips(Actor);
                if (_actions.Length != 0) Render();
            }
            if (_track == null) return true;
            // Keep the final pose for a rendered frame. Seeking to the end by
            // hand stays paused there, so it can still be inspected frame by frame.
            if (_deathSlot >= 0 && _track.Clock.FinishedNaturally)
            {
                var ended = (_deathSlot, _track.Clock);
                Stop();
                _finishedDeath = ended;
                Render();
                return true;
            }
            ulong now = Time.GetTicksUsec();
            // Don't skip a whole clip after a debugger break or a window switch.
            var window = _track.Clock.Advance(Math.Min((now - _lastTick) / 1000000d, .1d));
            _lastTick = now;
            if (!_track.Sample()) return false;
            _effects.Update(window, _track.Clock);
            Progress();
            return true;
        }

        internal void Stop()
        {
            _deathSlot = -1;
            _finishedDeath = null;
            _effects.StopAudio();
            _effects.Clear();
            var track = _track;
            _track = null;
            try { track?.Dispose(); }
            catch (Exception e) { Plugin.Log.Warn("预览结束后恢复待机失败 " + e.Message); }
        }
    }
}
