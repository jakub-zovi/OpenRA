#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Generic;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	/// <summary>
	/// Always-on voice command panel: mic status plus the last few orders,
	/// each with what the player said, HQ's reply and what was executed.
	/// </summary>
	public class VoiceOverlayLogic : ChromeLogic
	{
		static readonly Color StatusRed = Color.FromArgb(255, 224, 68, 43);
		static readonly Color StatusYellow = Color.FromArgb(255, 240, 200, 60);
		static readonly Color StatusGray = Color.FromArgb(255, 150, 150, 150);
		static readonly Color You = Color.FromArgb(255, 255, 255, 255);
		static readonly Color Hq = Color.FromArgb(255, 123, 216, 143);
		static readonly Color Done = Color.FromArgb(255, 170, 178, 170);

		[ObjectCreator.UseCtor]
		public VoiceOverlayLogic(Widget widget)
		{
			// Push-to-talk: hold SPACE in the game window. The voice helper polls GET /ptt.
			var ptt = widget.GetOrNull<LogicKeyListenerWidget>("VOICE_PTT");
			ptt?.AddHandler(e =>
			{
				if (e.Key != Keycode.SPACE || e.Modifiers != Modifiers.None)
					return false;

				VoiceOverlayState.PushToTalk = e.Event == KeyInputEvent.Down;
				return true;
			});

			var title = widget.GetOrNull<LabelWidget>("COMMANDER_TITLE");
			if (title != null)
				title.GetText = () => "COMMANDER";

			var name = widget.GetOrNull<LabelWidget>("COMMANDER_NAME");
			if (name != null)
				name.GetText = () => VoiceOverlayState.Commander;

			var status = widget.Get<LabelWidget>("VOICE_STATUS");
			status.GetText = () =>
			{
				var blink = Environment.TickCount64 / 600 % 2 == 0;
				return VoiceOverlayState.Status switch
				{
					_ when VoiceOverlayState.PushToTalk => "MIC LIVE  |  RECORDING" + (blink ? "  ..." : ""),
					"LISTENING" => "HOLD SPACE TO TALK",
					"HEARING" => "MIC LIVE  |  HEARING YOU",
					"THINKING" => "HQ  |  THINKING...",
					"" or null => "VOICE OFF",
					var s => s,
				};
			};
			status.GetColor = () => VoiceOverlayState.PushToTalk ? StatusRed : VoiceOverlayState.Status switch
			{
				"LISTENING" => StatusGray,
				"THINKING" => StatusYellow,
				"" or null => StatusGray,
				_ => StatusRed,
			};

			var hint = widget.GetOrNull<LabelWidget>("VOICE_HINT");
			if (hint != null)
			{
				hint.IsVisible = () => VoiceOverlayState.Snapshot().Length == 0;
				hint.GetText = () => "Hold SPACE and say an order, e.g. \"send the tanks to attack from the north\"";
				hint.GetColor = () => StatusGray;
			}

			// Rows are laid out oldest (index 0) to newest (last); history fills from the bottom.
			var history = new CachedTransform<long, VoiceOverlayState.Entry[]>(_ => VoiceOverlayState.Snapshot());
			VoiceOverlayState.Entry EntryFor(int row)
			{
				var entries = history.Update(VoiceOverlayState.UpdatedAtMs);
				var index = entries.Length - VoiceOverlayState.MaxEntries + row;
				return index >= 0 && index < entries.Length ? entries[index] : null;
			}

			for (var row = 0; row < VoiceOverlayState.MaxEntries; row++)
			{
				var r = row;

				// Older rows fade so the newest order stands out.
				var fade = (VoiceOverlayState.MaxEntries - 1 - r) * 70;

				Bind(widget.Get<LabelWidget>($"VOICE_YOU_{r}"), () => EntryFor(r) is { } e && e.You != "" ? "YOU:  " + e.You : "", Dim(You, fade));
				Bind(widget.Get<LabelWidget>($"VOICE_HQ_{r}"), () => EntryFor(r) is { } e && e.Hq != "" ? "HQ:  " + e.Hq : "", Dim(Hq, fade));
				Bind(widget.Get<LabelWidget>($"VOICE_DONE_{r}"), () => EntryFor(r) is { } e && e.Done != "" ? ">  " + e.Done : "", Dim(Done, fade));
			}
		}

		static Color Dim(Color c, int amount)
		{
			return Color.FromArgb(Math.Max(90, 255 - amount), c.R, c.G, c.B);
		}

		/// <summary>Binds text that is shortened with "..." so it never runs past the label's width.</summary>
		static void Bind(LabelWidget label, Func<string> text, Color color)
		{
			var font = Game.Renderer.Fonts[label.Font];
			var cache = new Dictionary<(string, int), string>();
			label.GetText = () =>
			{
				var t = text();
				var width = label.Bounds.Width;
				if (t == "" || width <= 0)
					return t;

				if (!cache.TryGetValue((t, width), out var fitted))
				{
					if (cache.Count > 64)
						cache.Clear();

					fitted = cache[(t, width)] = WidgetUtils.TruncateText(t, width, font);
				}

				return fitted;
			};
			label.GetColor = () => color;
		}
	}
}
