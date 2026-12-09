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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.Graphics;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>Text shown by the in-game voice overlay. Written by the HTTP thread, read by the UI.</summary>
	public static class VoiceOverlayState
	{
		public sealed class Entry
		{
			public string You = "";
			public string Hq = "";
			public string Done = "";
		}

		public const int MaxEntries = 5;
		static readonly object Sync = new();
		static readonly List<Entry> History = [];

		public static volatile string Status = "";
		public static long UpdatedAtMs;

		/// <summary>Partial transcript while the player is still talking (empty when not recording).</summary>
		public static volatile string Live = "";

		/// <summary>Name shown under the commander portrait.</summary>
		public static volatile string Commander = "GROK";

		/// <summary>True while the player holds the push-to-talk key in the game window.</summary>
		public static volatile bool PushToTalk;

		/// <summary>Starts a new entry for a spoken order (oldest entries drop off).</summary>
		public static void PushOrder(string you)
		{
			lock (Sync)
			{
				History.Add(new Entry { You = you });
				while (History.Count > MaxEntries)
					History.RemoveAt(0);
			}
		}

		/// <summary>Fills in HQ's reply and the executed-actions summary of the newest entry.</summary>
		public static void SetResult(string hq, string done)
		{
			lock (Sync)
			{
				if (History.Count == 0)
					History.Add(new Entry());

				var e = History[^1];
				if (hq != null)
					e.Hq = hq;
				if (done != null)
					e.Done = done;
			}
		}

		public static void Clear()
		{
			lock (Sync)
				History.Clear();
		}

		/// <summary>Copy of the history, oldest first.</summary>
		public static Entry[] Snapshot()
		{
			lock (Sync)
				return History.Select(e => new Entry { You = e.You, Hq = e.Hq, Done = e.Done }).ToArray();
		}
	}

	[TraitLocation(SystemActors.World)]
	[Desc("Local HTTP bridge so an external voice/LLM companion can read game state and issue orders for the local player.")]
	public sealed class VoiceBridgeInfo : TraitInfo
	{
		[Desc("Port of the local HTTP server (localhost only).")]
		public readonly int Port = 8787;

		[Desc("How often (in ticks) the state snapshot is refreshed.")]
		public readonly int SnapshotInterval = 10;

		public override object Create(ActorInitializer init) { return new VoiceBridge(this); }
	}

	public sealed class VoiceBridge : ITick, IWorldLoaded, INotifyActorDisposing
	{
		sealed class PendingCommand
		{
			public JsonArray Actions;
			public readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
		}

		readonly VoiceBridgeInfo info;
		readonly ConcurrentQueue<PendingCommand> pending = new();
		readonly Dictionary<ProductionQueue, int> lastPlaceAttempt = [];
		World world;
		WorldRenderer worldRenderer;
		volatile string snapshot = "{\"ready\":false}";
		int ticks;
		bool cameraCentered;

		public VoiceBridge(VoiceBridgeInfo info)
		{
			this.info = info;
		}

		void IWorldLoaded.WorldLoaded(World w, WorldRenderer wr)
		{
			world = w;
			worldRenderer = wr;
			VoiceBridgeServer.Attach(this, info.Port);
		}

		void INotifyActorDisposing.Disposing(Actor self)
		{
			VoiceBridgeServer.Detach(this);
			while (pending.TryDequeue(out var p))
				p.Result.TrySetResult("{\"ok\":false,\"error\":\"game ended\"}");
		}

		void ITick.Tick(Actor self)
		{
			var player = world.LocalPlayer;
			if (player == null || world.IsGameOver && world.IsReplay)
				return;

			while (pending.TryDequeue(out var p))
			{
				try
				{
					p.Result.TrySetResult(Execute(player, p.Actions));
				}
				catch (Exception e)
				{
					p.Result.TrySetResult(JsonSerializer.Serialize(new { ok = false, error = e.Message }));
				}
			}

			if (!cameraCentered && world.WorldTick >= 3)
			{
				var home = world.ActorsHavingTrait<BaseBuilding>().FirstOrDefault(a => a.Owner == player && a.IsInWorld);
				if (home != null)
					worldRenderer?.Viewport.Center(home.CenterPosition);

				cameraCentered = true;
			}

			AutoPlaceBuildings(player);

			if (ticks++ % info.SnapshotInterval == 0)
				snapshot = BuildSnapshot(player);
		}

		public string Snapshot => snapshot;

		public Task<string> Enqueue(JsonArray actions)
		{
			var p = new PendingCommand { Actions = actions };
			pending.Enqueue(p);
			return p.Result.Task;
		}

		// ---------- State ----------

		static string DisplayName(ActorInfo ai)
		{
			var tooltip = ai.TraitInfos<TooltipInfo>().FirstOrDefault();
			if (tooltip?.Name == null)
				return ai.Name;

			try
			{
				return FluentProvider.GetMessage(tooltip.Name);
			}
			catch
			{
				return ai.Name;
			}
		}

		IEnumerable<ProductionQueue> Queues(Player player)
		{
			return world.ActorsWithTrait<ProductionQueue>()
				.Where(t => t.Actor.Owner == player && !t.Actor.IsDead && t.Actor.IsInWorld && t.Trait.Enabled)
				.Select(t => t.Trait);
		}

		string BuildSnapshot(Player player)
		{
			var units = new JsonArray();
			var enemies = new JsonArray();

			foreach (var a in world.Actors)
			{
				if (a.IsDead || !a.IsInWorld || a.OccupiesSpace == null)
					continue;

				var health = a.TraitOrDefault<IHealth>();
				if (health == null)
					continue;

				var isBuilding = a.Info.HasTraitInfo<BuildingInfo>();
				if (a.Owner == player)
				{
					units.Add(new JsonObject
					{
						["id"] = a.ActorID,
						["type"] = a.Info.Name,
						["name"] = DisplayName(a.Info),
						["x"] = a.Location.X,
						["y"] = a.Location.Y,
						["hp"] = health.HP * 100 / Math.Max(1, health.MaxHP),
						["building"] = isBuilding,
						["idle"] = a.IsIdle,
					});
				}
				else if (player.RelationshipWith(a.Owner) == PlayerRelationship.Enemy && a.CanBeViewedByPlayer(player))
				{
					enemies.Add(new JsonObject
					{
						["id"] = a.ActorID,
						["type"] = a.Info.Name,
						["name"] = DisplayName(a.Info),
						["x"] = a.Location.X,
						["y"] = a.Location.Y,
						["hp"] = health.HP * 100 / Math.Max(1, health.MaxHP),
						["building"] = isBuilding,
						["defense"] = isBuilding && a.Info.HasTraitInfo<ArmamentInfo>(),
					});
				}
			}

			var production = new JsonArray();
			foreach (var q in Queues(player))
			{
				var current = q.AllQueued().FirstOrDefault();
				production.Add(new JsonObject
				{
					["queue"] = q.Info.Type,
					["buildable"] = new JsonArray(q.BuildableItems()
						.Select(i => (JsonNode)new JsonObject { ["type"] = i.Name, ["name"] = DisplayName(i) }).ToArray()),
					["current"] = current?.Item,
					["progress"] = current == null || current.TotalTime == 0 ? 0 : 100 - current.RemainingTime * 100 / current.TotalTime,
					["queued"] = q.AllQueued().Count(),
				});
			}

			var resources = player.PlayerActor.TraitOrDefault<PlayerResources>();
			var bounds = world.Map.Bounds;
			var state = new JsonObject
			{
				["ready"] = true,
				["tick"] = world.WorldTick,
				["player"] = player.ResolvedPlayerName,
				["faction"] = player.Faction.InternalName,
				["cash"] = resources?.GetCashAndResources() ?? 0,
				["map"] = new JsonObject
				{
					["title"] = world.Map.Title,
					["left"] = bounds.Left,
					["top"] = bounds.Top,
					["right"] = bounds.Right,
					["bottom"] = bounds.Bottom,
				},
				["units"] = units,
				["enemies"] = enemies,
				["production"] = production,
			};

			return state.ToJsonString();
		}

		// ---------- Commands ----------

		List<Actor> ResolveUnits(Player player, JsonNode node)
		{
			var result = new List<Actor>();
			if (node is not JsonArray ids)
				return result;

			foreach (var idNode in ids)
			{
				var id = idNode.GetValue<uint>();
				var a = world.GetActorById(id);
				if (a != null && a.Owner == player && !a.IsDead && a.IsInWorld)
					result.Add(a);
			}

			return result;
		}

		CPos ReadCell(JsonObject action)
		{
			return new CPos(action["x"].GetValue<int>(), action["y"].GetValue<int>());
		}

		/// <summary>Optional "via": [[x,y], ...] waypoints to pass through before the final order.</summary>
		static List<CPos> ReadWaypoints(JsonObject action)
		{
			var result = new List<CPos>();
			if (action["via"] is not JsonArray via)
				return result;

			foreach (var p in via)
			{
				if (p is JsonArray xy && xy.Count == 2)
					result.Add(new CPos(xy[0].GetValue<int>(), xy[1].GetValue<int>()));
				else if (p is JsonObject o)
					result.Add(new CPos(o["x"].GetValue<int>(), o["y"].GetValue<int>()));
			}

			return result;
		}

		string Execute(Player player, JsonArray actions)
		{
			var results = new JsonArray();
			foreach (var node in actions)
			{
				var action = node.AsObject();
				var type = action["type"]?.GetValue<string>() ?? "";
				string error = null;
				var count = 0;

				try
				{
					switch (type)
					{
						case "move":
						case "attack_move":
						{
							var cell = ReadCell(action);
							var orderName = type == "move" ? "Move" : "AttackMove";
							var via = ReadWaypoints(action);
							var queued = action["queued"]?.GetValue<bool>() ?? false;
							foreach (var a in ResolveUnits(player, action["units"]))
							{
								// Waypoints first (plain moves), then the final order queued behind them.
								var q = queued;
								foreach (var w in via)
								{
									world.IssueOrder(new Order("Move", a, Target.FromCell(world, w), q));
									q = true;
								}

								world.IssueOrder(new Order(orderName, a, Target.FromCell(world, cell), q));
								count++;
							}

							break;
						}

						case "attack":
						{
							var target = world.GetActorById(action["target"].GetValue<uint>());
							if (target == null || target.IsDead || !target.CanBeViewedByPlayer(player))
							{
								error = "target not visible";
								break;
							}

							var attackVia = ReadWaypoints(action);
							var attackQueued = action["queued"]?.GetValue<bool>() ?? false;
							foreach (var a in ResolveUnits(player, action["units"]))
							{
								var q = attackQueued;
								foreach (var w in attackVia)
								{
									world.IssueOrder(new Order("Move", a, Target.FromCell(world, w), q));
									q = true;
								}

								world.IssueOrder(new Order("Attack", a, Target.FromActor(target), q));
								count++;
							}

							break;
						}

						case "stop":
						case "deploy":
						{
							var orderName = type == "stop" ? "Stop" : "DeployTransform";
							foreach (var a in ResolveUnits(player, action["units"]))
							{
								world.IssueOrder(new Order(orderName, a, false));
								count++;
							}

							break;
						}

						case "rally":
						{
							var cell = ReadCell(action);
							foreach (var a in ResolveUnits(player, action["units"]))
							{
								world.IssueOrder(new Order("SetRallyPoint", a, Target.FromCell(world, cell), false) { SuppressVisualFeedback = true });
								count++;
							}

							break;
						}

						case "produce":
						{
							var item = action["item"].GetValue<string>();
							var amount = action["count"]?.GetValue<int>() ?? 1;
							var queue = Queues(player).FirstOrDefault(q => q.BuildableItems().Any(i => i.Name == item));
							if (queue == null)
							{
								error = $"'{item}' cannot be built right now";
								break;
							}

							world.IssueOrder(Order.StartProduction(queue.Actor, item, amount));
							count = amount;
							break;
						}

						case "camera":
						{
							var cell = ReadCell(action);
							worldRenderer?.Viewport.Center(world.Map.CenterOfCell(cell));
							count = 1;
							break;
						}

						default:
							error = $"unknown action type '{type}'";
							break;
					}
				}
				catch (Exception e)
				{
					error = e.Message;
				}

				var r = new JsonObject { ["type"] = type, ["ok"] = error == null, ["count"] = count };
				if (error != null)
					r["error"] = error;
				else if (count == 0 && type != "camera")
					r["warning"] = "no matching units";

				results.Add(r);
			}

			return new JsonObject { ["ok"] = true, ["results"] = results }.ToJsonString();
		}

		// ---------- Automatic building placement (there is no mouse) ----------

		void AutoPlaceBuildings(Player player)
		{
			foreach (var queue in Queues(player))
			{
				var done = queue.AllQueued().FirstOrDefault(i => i.Done);
				if (done == null)
					continue;

				var ai = world.Map.Rules.Actors[done.Item];
				var bi = ai.TraitInfoOrDefault<BuildingInfo>();
				if (bi == null)
					continue;

				if (lastPlaceAttempt.TryGetValue(queue, out var last) && world.WorldTick - last < 25)
					continue;

				lastPlaceAttempt[queue] = world.WorldTick;

				var cell = FindPlacement(player, ai, bi);
				if (cell == null)
					continue;

				world.IssueOrder(new Order("PlaceBuilding", player.PlayerActor, Target.FromCell(world, cell.Value), false)
				{
					TargetString = done.Item,
					ExtraLocation = new CPos(0, 0),
					ExtraData = queue.Actor.ActorID,
					SuppressVisualFeedback = true
				});
			}
		}

		CPos? FindPlacement(Player player, ActorInfo ai, BuildingInfo bi)
		{
			var baseActor = world.ActorsHavingTrait<BaseBuilding>()
				.Where(a => a.Owner == player && !a.IsDead && a.IsInWorld)
				.OrderByDescending(a => a.Info.HasTraitInfo<BaseProviderInfo>())
				.FirstOrDefault();

			if (baseActor == null)
				return null;

			var center = baseActor.Location;
			foreach (var cell in world.Map.FindTilesInAnnulus(center, 2, 14))
			{
				if (world.CanPlaceBuilding(cell, ai, bi, null) && bi.IsCloseEnoughToBase(world, player, ai, cell))
					return cell;
			}

			return null;
		}
	}

	/// <summary>One HTTP listener for the whole process, routed to the currently loaded world.</summary>
	static class VoiceBridgeServer
	{
		static readonly object Sync = new();
		static HttpListener listener;
		static volatile VoiceBridge current;

		public static void Attach(VoiceBridge bridge, int port)
		{
			current = bridge;
			lock (Sync)
			{
				if (listener != null)
					return;

				try
				{
					listener = new HttpListener();
					listener.Prefixes.Add($"http://localhost:{port}/");
					listener.Start();
					new Thread(Loop) { IsBackground = true, Name = "VoiceBridge" }.Start();
					Log.Write("debug", $"VoiceBridge listening on http://localhost:{port}/");
				}
				catch (Exception e)
				{
					Log.Write("debug", $"VoiceBridge failed to start: {e.Message}");
					listener = null;
				}
			}
		}

		public static void Detach(VoiceBridge bridge)
		{
			if (current == bridge)
				current = null;
		}

		static void Loop()
		{
			while (listener != null && listener.IsListening)
			{
				HttpListenerContext ctx;
				try
				{
					ctx = listener.GetContext();
				}
				catch
				{
					return;
				}

				Task.Run(() => Handle(ctx));
			}
		}

		static async Task Handle(HttpListenerContext ctx)
		{
			var status = 200;
			string body;
			try
			{
				var path = ctx.Request.Url.AbsolutePath.TrimEnd('/');
				var method = ctx.Request.HttpMethod;
				var bridge = current;

				if (method == "GET" && path == "/health")
					body = JsonSerializer.Serialize(new { ok = true, inGame = bridge != null });
				else if (method == "GET" && path == "/ptt")
					body = VoiceOverlayState.PushToTalk ? "{\"held\":true}" : "{\"held\":false}";
				else if (method == "GET" && path == "/state")
					body = bridge?.Snapshot ?? "{\"ready\":false}";
				else if (method == "POST" && path == "/command")
				{
					if (bridge == null)
					{
						status = 409;
						body = "{\"ok\":false,\"error\":\"no game running\"}";
					}
					else
					{
						var json = JsonNode.Parse(await ReadBody(ctx));
						var actions = json is JsonArray arr ? arr : json["actions"].AsArray();
						var task = bridge.Enqueue(actions);
						var finished = await Task.WhenAny(task, Task.Delay(3000));
						body = finished == task ? task.Result : "{\"ok\":false,\"error\":\"timed out waiting for game tick\"}";
					}
				}
				else if (method == "POST" && path == "/overlay")
				{
					var json = JsonNode.Parse(await ReadBody(ctx)).AsObject();
					string Str(string key) => json[key]?.GetValue<string>();
					if (json.ContainsKey("status"))
						VoiceOverlayState.Status = Str("status") ?? "";
					if (json.ContainsKey("live"))
						VoiceOverlayState.Live = Str("live") ?? "";
					if (!string.IsNullOrEmpty(Str("commander")))
						VoiceOverlayState.Commander = Str("commander");
					if (json["clear"]?.GetValue<bool>() == true)
						VoiceOverlayState.Clear();
					if (!string.IsNullOrEmpty(Str("order")))
						VoiceOverlayState.PushOrder(Str("order"));
					if (json.ContainsKey("hq") || json.ContainsKey("done"))
						VoiceOverlayState.SetResult(Str("hq"), Str("done"));
					VoiceOverlayState.UpdatedAtMs = Environment.TickCount64;
					body = "{\"ok\":true}";
				}
				else
				{
					status = 404;
					body = "{\"ok\":false,\"error\":\"not found\"}";
				}
			}
			catch (Exception e)
			{
				status = 400;
				body = JsonSerializer.Serialize(new { ok = false, error = e.Message });
			}

			try
			{
				var bytes = Encoding.UTF8.GetBytes(body);
				ctx.Response.StatusCode = status;
				ctx.Response.ContentType = "application/json";
				ctx.Response.AddHeader("Access-Control-Allow-Origin", "*");
				ctx.Response.ContentLength64 = bytes.Length;
				await ctx.Response.OutputStream.WriteAsync(bytes);
				ctx.Response.Close();
			}
			catch { }
		}

		static async Task<string> ReadBody(HttpListenerContext ctx)
		{
			using var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8);
			return await reader.ReadToEndAsync();
		}
	}
}
