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
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Widgets;

namespace OpenRA.Mods.Common.Widgets.Logic
{
	/// <summary>Large on-screen panel showing what the voice companion heard and how HQ replied.</summary>
	public class VoiceOverlayLogic : ChromeLogic
	{
		static readonly Color Listening = Color.FromArgb(255, 224, 68, 43);
		static readonly Color Thinking = Color.FromArgb(255, 240, 200, 60);
		static readonly Color Reply = Color.FromArgb(255, 123, 216, 143);

		[ObjectCreator.UseCtor]
		public VoiceOverlayLogic(Widget widget)
		{
			// Always visible: the panel is the main UI of a voice-controlled game.

			var status = widget.Get<LabelWidget>("VOICE_STATUS");
			status.GetText = () =>
			{
				var s = VoiceOverlayState.Status;
				var blink = Environment.TickCount64 / 600 % 2 == 0;
				return s switch
				{
					"LISTENING" => blink ? ">> LISTENING <<" : "   LISTENING",
					"HEARING" => ">> HEARING <<",
					"THINKING" => "HQ IS THINKING...",
					"" or null => "VOICE OFF",
					_ => s,
				};
			};
			status.GetColor = () => VoiceOverlayState.Status == "THINKING" ? Thinking : Listening;

			var heard = widget.Get<LabelWidget>("VOICE_HEARD");
			var heardFit = Fit(heard);
			heard.GetText = () =>
			{
				var h = VoiceOverlayState.Heard;
				return string.IsNullOrEmpty(h) ? "Say an order..." : heardFit.Update($"“{h}”");
			};

			var reply = widget.Get<LabelWidget>("VOICE_REPLY");
			var replyFit = Fit(reply);
			reply.GetText = () =>
			{
				var r = VoiceOverlayState.Reply;
				return string.IsNullOrEmpty(r) ? "" : replyFit.Update("HQ: " + r);
			};
			reply.GetColor = () => Reply;
		}

		/// <summary>Shortens text with an ellipsis so it fits the label width (cached per input string).</summary>
		static CachedTransform<string, string> Fit(LabelWidget label)
		{
			return new CachedTransform<string, string>(t =>
				WidgetUtils.TruncateText(t, label.Bounds.Width, Game.Renderer.Fonts[label.Font]));
		}
	}
}
