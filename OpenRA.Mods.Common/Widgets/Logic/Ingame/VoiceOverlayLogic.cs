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
using System.Linq;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	/// <summary>
	/// Always-on voice command panel: commander portrait, mic status and a chat-style log
	/// of recent orders (what the player said, HQ's reply, what was executed). Long text wraps;
	/// the oldest lines scroll off the top.
	/// </summary>
	public class VoiceOverlayLogic : ChromeLogic
	{
		const int MaxLines = 10;

		static readonly Color StatusRed = Color.FromArgb(255, 224, 68, 43);
		static readonly Color StatusYellow = Color.FromArgb(255, 240, 200, 60);
		static readonly Color StatusGray = Color.FromArgb(255, 150, 150, 150);
		static readonly Color You = Color.FromArgb(255, 255, 255, 255);
		static readonly Color Hq = Color.FromArgb(255, 123, 216, 143);
		static readonly Color Done = Color.FromArgb(255, 170, 178, 170);
		static readonly Color Live = Color.FromArgb(255, 255, 220, 150);

		readonly record struct Line(string Text, string Font, Color Color);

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
				hint.IsVisible = () => VoiceOverlayState.Snapshot().Length == 0 && string.IsNullOrEmpty(VoiceOverlayState.Live);
				hint.GetText = () => "Hold SPACE and say an order, e.g. \"build two tanks\" or \"attack the enemy base\"";
				hint.GetColor = () => StatusGray;
			}

			var labels = Enumerable.Range(0, MaxLines).Select(i => widget.Get<LabelWidget>($"VOICE_LINE_{i}")).ToArray();

			// Rebuild the wrapped lines only when the log changes.
			var lines = new CachedTransform<long, Line[]>(_ => BuildLines(VoiceOverlayState.Snapshot(), VoiceOverlayState.Live, labels[0].Bounds.Width));

			for (var i = 0; i < MaxLines; i++)
			{
				var label = labels[i];
				var slot = i;

				// Bottom-aligned like a chat: the newest line sits in the last slot.
				Line? LineFor()
				{
					var all = lines.Update(VoiceOverlayState.UpdatedAtMs);
					var index = all.Length - MaxLines + slot;
					return index >= 0 ? all[index] : null;
				}

				label.GetText = () =>
				{
					var l = LineFor();
					if (l == null)
						return "";

					label.Font = l.Value.Font;
					return l.Value.Text;
				};
				label.GetColor = () => LineFor()?.Color ?? You;
			}
		}

		static Line[] BuildLines(VoiceOverlayState.Entry[] entries, string live, int width)
		{
			// The live line (what the player is saying right now) always gets the bottom of the panel.
			var liveBlock = new List<Line>();
			if (!string.IsNullOrEmpty(live))
				Add(liveBlock, "YOU:  " + live + " _", "MediumBold", Live, width);

			// Walk from the newest order back and keep only whole orders that fit,
			// so the top of the panel never starts mid-sentence.
			var blocks = new List<List<Line>>();
			var total = liveBlock.Count;
			for (var e = entries.Length - 1; e >= 0; e--)
			{
				// Older orders fade so the newest stands out.
				var fade = (entries.Length - 1 - e) * 60;
				var entry = entries[e];
				var block = new List<Line>();
				Add(block, entry.You == "" ? "" : "YOU:  " + entry.You, "MediumBold", Dim(You, fade), width);
				Add(block, entry.Hq == "" ? "" : "HQ:  " + entry.Hq, "Bold", Dim(Hq, fade), width);
				Add(block, entry.Done == "" ? "" : ">  " + entry.Done, "Regular", Dim(Done, fade), width);

				if (total + block.Count > MaxLines && blocks.Count > 0)
					break;

				blocks.Insert(0, block);
				total += block.Count;
			}

			return blocks.SelectMany(b => b).Concat(liveBlock).ToArray();
		}

		static void Add(List<Line> lines, string text, string font, Color color, int width)
		{
			if (string.IsNullOrEmpty(text))
				return;

			var wrapped = width > 0 ? WidgetUtils.WrapText(text, width, Game.Renderer.Fonts[font]) : text;
			var first = true;
			foreach (var part in wrapped.Split('\n'))
			{
				// Indent continuation lines so each message reads as one block.
				lines.Add(new Line(first ? part : "      " + part.TrimStart(), font, color));
				first = false;
			}
		}

		static Color Dim(Color c, int amount)
		{
			return Color.FromArgb(Math.Max(90, 255 - amount), c.R, c.G, c.B);
		}
	}
}
