using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ServerLib.Handlers;
using ServerLib.Json.Classes;
using ServerLib.Utilities;

namespace ServerLib.Controllers
{
    /// <summary>
    /// Weapon and armour repair at a trader (client 0.1.0.1002, ported from 0.1.0.1191's RepairInfoWindow).
    /// POST /client/repair/exec {"tid": trader id, "items": [{"_id": item id, "count": durability points}]}.
    ///
    /// Same rules as the client window (RepairerParametersPanel / ConditionCharacteristicsSlider):
    ///   - the trader's terms are the "repair" section of its own file Files/traders/{tid}.json (getTradersList gets the
    ///     same section, ApplyTerms); "availability": false or missing = the trader
    ///     does not repair (1191's client had no such field and offered every trader); quality = % of the current max durability a repair takes off; items whose template
    ///     or category is in excluded_category / excluded_id_list are refused.
    ///   - price (roubles) = (RepairCost + RepairCost * price_rate / 100) * points * currency_coefficient, rounded down;
    ///     RepairCost is the item template's (_props.RepairCost, 0 = free).
    ///   - at most max - current - (quality * max / 100) points; then max -= quality * max / 100, current += points,
    ///     current = max when within 0.1 of it.
    ///   - peak (the template maximum): armour = _props.MaxDurability or armorPoints; weapons = 100.
    /// Money is taken from rouble stacks in the stash. The answer is the items/moving format (money stacks changed or
    /// removed, the repaired item with its new upd), which the client applies; 1191's client only read the error.
    /// </summary>
    public static class RepairController
    {
        const string RoublesTpl = InventoryHelper.RoublesTpl;

        public static string Exec(string sessionId, JObject body)
        {
            var ch = CharacterController.GetCharacter(sessionId);
            if (ch == null) return Web.ResponseControl.GetBody("null", 1, "Character not found");
            string tid = body["tid"]?.ToString() ?? "";
            var terms = Terms(tid);
            if (terms == null || !Available(terms)) return Refuse($"Trader {tid} does not repair");
            float quality = terms.Value<float?>("quality") ?? (float.TryParse(terms["quality"]?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var q) ? q : 0f);
            float priceRate = Num(terms["price_rate"]);
            float coefficient = terms["currency_coefficient"] == null ? 1f : Num(terms["currency_coefficient"]);
            var excludedCategories = (terms["excluded_category"] as JArray)?.Select(t => t.ToString()).ToHashSet() ?? new HashSet<string>();
            var excludedIds = (terms["excluded_id_list"] as JArray)?.Select(t => t.ToString()).ToHashSet() ?? new HashSet<string>();

            var result = new ItemController.MoveItems { items = new() };
            long total = 0;
            var plan = new List<(Character.Item item, float max, float current, float points)>();
            foreach (var entry in body["items"] as JArray ?? new JArray())
            {
                string id = entry["_id"]?.ToString() ?? "";
                float points = Num(entry["count"]);
                var item = ch.Inventory.Items.FirstOrDefault(i => i != null && i.Id == id);
                if (item == null) return Refuse($"Item {id} not found");
                var template = InventoryHelper.GetTemplate(item.Tpl);
                int peak = Peak(template);
                if (peak <= 0) return Refuse($"Item {id} ({item.Tpl}) cannot be repaired");
                if (excludedIds.Contains(item.Tpl) || Lineage(item.Tpl).Any(excludedCategories.Contains))
                    return Refuse($"Trader {tid} does not repair {item.Tpl}");
                float current = item.Upd?.Durability ?? peak;
                float max = item.Upd?.MaxDurability ?? peak;
                float loss = quality * max / 100f;
                float allowed = max - current - loss;
                if (points <= 0 || allowed <= 0) return Refuse($"Item {id}: nothing to repair ({current:0.#}/{max:0.#})");
                if (points > allowed + 0.05f) points = allowed; // the slider's maximum, with float slack
                long cost = template?.Props?.RepairCost ?? 0;
                // 2026-12-04: Clean Operations lowers repair prices
                total += (long)((cost + cost * priceRate / 100f) * points * coefficient * SkillsController.RepairFactor(ch));
                plan.Add((item, max, current, points));
            }
            if (plan.Count == 0) return Refuse("Nothing to repair");

            var money = RoubleStacks(ch);
            long have = money.Sum(m => (long)(m.Upd?.StackObjectsCount ?? 1));
            if (have < total) return Refuse($"Not enough money: {total} RUB needed, {have} in the stash");
            long owed = total;
            foreach (var stack in money.OrderBy(m => m.Upd?.StackObjectsCount ?? 1))
            {
                if (owed <= 0) break;
                int count = stack.Upd?.StackObjectsCount ?? 1;
                int take = (int)Math.Min(count, owed);
                owed -= take;
                TakeFromStack(ch, stack, take, result);
            }

            foreach (var (item, max, current, points) in plan)
            {
                float newMax = max - quality * max / 100f;
                float newCurrent = Math.Min(current + points, newMax);
                if (newMax - newCurrent < 0.1f) newCurrent = newMax;
                item.Upd ??= new Character.Upd();
                item.Upd.MaxDurability = newMax;
                item.Upd.Durability = newCurrent;
                if (!result.items.change.Contains(item)) result.items.change.Add(item);
                Debug.PrintInfo($"Repaired {item.Tpl} ({item.Id}) at {tid}: {current:0.#}/{max:0.#} -> {newCurrent:0.#}/{newMax:0.#}", "REPAIR");
            }
            Debug.PrintInfo($"Repair at {tid}: {total} RUB", "REPAIR");
            SaveHandler.SaveCharacter(sessionId, ch);
            return Web.ResponseControl.GetBody(JsonConvert.SerializeObject(result, Character.Converter.Settings));
        }

        /// <summary>Trader info sent to the client: repair.quality is a string in the trader files ("1"), the client's
        /// TraderRepairInfo.quality a float; numbers are written as numbers.</summary>
        public static void NormaliseTerms(JObject trader)
        {
            if (trader["repair"] is not JObject r) return;
            foreach (var key in new[] { "quality", "price_rate", "currency_coefficient" })
                if (r[key] != null && r[key]!.Type == JTokenType.String) r[key] = Num(r[key]);
        }

        static string Refuse(string message)
        {
            Debug.PrintWarn(message, "REPAIR");
            return Web.ResponseControl.GetBody("null", 228, message);
        }

        static float Num(JToken? t)
        {
            if (t == null || t.Type == JTokenType.Null) return 0f;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return t.Value<float>();
            return float.TryParse(t.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0f;
        }

        /// <summary>The template maximum the client uses as PeakDurability (Weapon: 100; GClass406 armour: the template's
        /// MaxDurability, else armorPoints); 0 = not repairable (caps, masks, anything else).</summary>
        public static int Peak(Item.Base? template)
        {
            var p = template?.Props;
            if (p == null) return 0;
            if (p.ArmorPoints.HasValue && p.ArmorPoints.Value > 0)
                return (int)(p.MaxDurability.HasValue && p.MaxDurability.Value > 0 ? p.MaxDurability.Value : p.ArmorPoints.Value);
            if (!string.IsNullOrEmpty(p.WeapClass)) return 100;
            return 0;
        }

        /// <summary>The template and its parent nodes.</summary>
        static IEnumerable<string> Lineage(string tpl)
        {
            string? id = tpl;
            for (int guard = 0; !string.IsNullOrEmpty(id) && guard < 32; guard++)
            {
                yield return id!;
                id = InventoryHelper.GetTemplate(id!)?.Parent;
            }
        }

        /// <summary>The "repair" section of Files/traders/{tid}.json, or null.</summary>
        static JObject? FileTerms(string tid)
        {
            if (string.IsNullOrEmpty(tid) || tid.Contains('/') || tid.Contains('\\') || tid.Contains("..")) return null;
            try
            {
                string? path = Modding.GameFiles.PathOf($"traders/{tid}.json"); // 2026-12-06: or a mod's
                if (path == null) return null;
                var file = JToken.Parse(File.ReadAllText(path));
                var trader = (file is JObject f && f["data"] is JObject d ? d : file) as JObject;
                return trader?["repair"] as JObject;
            }
            catch (Exception ex)
            {
                Debug.PrintError($"Repair terms of {tid}: {ex.Message}", "REPAIR");
                return null;
            }
        }

        /// <summary>The trader's repair terms: its own file's (the trader's JSON decides, user 2026-11-19); none for a
        /// trader without a file.</summary>
        static JObject? Terms(string tid)
        {
            if (string.IsNullOrEmpty(tid) || tid.Contains('/') || tid.Contains('\\') || tid.Contains("..")) return null;
            // 0.5.0 (2026-12-01): traderList.json is gone (the trader list is made from the trader files, TraderRegistry);
            // a trader without a file has no terms
            return FileTerms(tid);
        }

        /// <summary>repair.availability is true (bool, 1, or "true"); missing = false.</summary>
        public static bool Available(JObject? terms)
        {
            var a = terms?["availability"];
            if (a == null || a.Type == JTokenType.Null) return false;
            if (a.Type == JTokenType.Boolean) return a.Value<bool>();
            if (a.Type == JTokenType.Integer) return a.Value<long>() != 0;
            var s = a.ToString();
            return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1";
        }

        /// <summary>A trader-list entry gets the "repair" section of the trader's own file, so the client sees the same
        /// terms at login (getTradersList) as after a trade (getTrader/{id} sends the file).</summary>
        public static void ApplyTerms(JObject trader)
        {
            var own = FileTerms(trader["_id"]?.ToString() ?? "");
            if (own != null) trader["repair"] = own.DeepClone();
        }

        /// <summary>Rouble stacks lying in the stash (directly or nested), like the client's count of cash in stash.</summary>
        static List<Character.Item> RoubleStacks(Character.Base ch)
        {
            string stash = ch.Inventory?.Stash ?? "";
            var byId = ch.Inventory!.Items.Where(i => i?.Id != null).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.First());
            bool UnderStash(Character.Item it)
            {
                string? parent = it.ParentId;
                for (int guard = 0; parent != null && guard < 64; guard++)
                {
                    if (parent == stash) return true;
                    parent = byId.TryGetValue(parent, out var p) ? p.ParentId : null;
                }
                return false;
            }
            return ch.Inventory.Items.Where(i => i != null && i.Tpl == RoublesTpl && UnderStash(i)).ToList();
        }

        static void TakeFromStack(Character.Base ch, Character.Item it, int count, ItemController.MoveItems result)
        {
            int have = it.Upd?.StackObjectsCount ?? 1;
            if (have - count > 0)
            {
                it.Upd!.StackObjectsCount = have - count;
                if (!result.items.change.Contains(it)) result.items.change.Add(it);
                return;
            }
            foreach (var part in InventoryHelper.GetTree(ch, it.Id))
            {
                ch.Inventory.Items.Remove(part);
                result.items.change.Remove(part);
                result.items.del.Add(part);
            }
        }
    }
}
