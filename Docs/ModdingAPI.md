# Modding API (server) — v2

Mods live in the server's `Mods/` folder, one folder per mod, named after its GUID. Admins install a mod by unzipping it
there and restarting the server (game data is read at start; most of it is also re-read when a file changes).

```
Mods/<guid>/
  mod.json          what the mod is (below)
  data/             game data, same layout as the server's Files/ (merged or added - see "Content")
  client/           files for the player's BepInEx/plugins/<guid>/ (downloaded by the game): DLLs, bundles/, icons/
  server/           server mod DLLs (IServerMod, or the older IPlugin) + their settings files
  gameserver/       BepInEx plugins for game servers (gameserver/config/* -> BepInEx/config/)
  forced.json       client config values forced by admins
Mods/mods_state.json   admin choices per mod {guid: {enabled, required}}
Mods/_generated/       written by the server: content server mods add in code (do not edit)
```

## mod.json

```json
{
  "guid": "com.you.mymod",
  "name": "My mod",
  "version": "1.0.0",
  "author": "you",
  "description": "What it does",
  "side": "server",            // client | server | both
  "required": false,           // players must have its client part to log in
  "restart": true,             // the game must restart to load its client part (BepInEx plugins)
  "apiVersion": 2,
  "loadOrder": 0,              // lower loads first (then dependencies, then guid)
  "dependencies": ["com.other.mod"],
  "configs": [{ "file": "server/settings.json", "editableBy": "admin", "side": "server" }]
}
```

A mod whose dependency is missing or disabled is skipped (logged).

## Content: data/

Everything the server serves comes from `Files/` plus the enabled mods' `data/` folders, in load order
(`ServerLib.Modding.GameFiles`). Two kinds of files:

**Merged** — your copy is a *patch*, deep-merged into the game's:
`static/items.json`, `static/globals.json`, `static/locations.json`, `static/handbook.json`,
`static/characteristics.json`, `locales/languages.json`, `locales/<lang>/global.json`, `locales/<lang>/menu.json`,
`locales/<lang>/quests.json`, `locales/<lang>/skills.json`, `configs/skill_trading.json`, `configs/skill_presets.json`,
`loot/tables.json`, `bot/loadouts.json`.

- Objects merge by key (only the fields you write change).
- Arrays of objects with `_id` or `id` merge by that id; other arrays are appended (plain values only when missing).
- `{"$replace": true, ...}` replaces the object it lands on; `{"$delete": true}` removes it.
- Files the game stores wrapped (`{"err":0,"errmsg":null,"data":{...}}`) may be patched wrapped or bare.

**Whole files** — everything else (`traders/<id>.json`, `assort/<id>.json`, `quests/<id>.json`, `loot/<map>.json`,
`res/trader/*.png`, `res/quest/*`, `res/banners/*`, `res/media/*`, `bot/*.json`, `characters/*.json`): your file is
added, or replaces the game's file with the same path (the last mod in load order wins; logged).

Example (`Tools/ModExamples/Mods/com.recon.example.content`, data only):

```
data/static/items.json            {"6b8e…0001": { full item template }}
data/locales/en/global.json       {"templates": {"node_6b8e…0001": {"Name", "ShortName", "Description"}},
                                   "trading":   {"node_<trader id>": {"FullName", "FirstName", "Nickname", "Location", "Description"}}}
data/traders/<trader id>.json     the trader (avatar "files/trader/avatar/example.png")
data/assort/<trader id>.json      {"items": [...], "barter_scheme": {...}, "loyal_level_items": {...}}
data/res/trader/example.png       the avatar
```

New items under existing categories need nothing on the game side: the game receives them with `/client/items`.
Item models come from the mod's `client/bundles/` (bundle path `assets/content/mods/<guid>/...`, see the SDK).

## Server code: IServerMod

Reference `ServerLib.dll` (+ `Newtonsoft.Json.dll`, `NetCoreServer` compile-time only); target net6.0. Put the DLL in
`Mods/<guid>/server/`. Each public class implementing `IServerMod` (or deriving from `ServerMod`) gets one instance:

```csharp
public class MyMod : ServerMod
{
    // before the game data loads and before the server takes requests
    public override void OnContent(ContentContext content)
    {
        content.AddItem(templateJObject);                          // static/items.json
        content.SetItemNames("en", id, "Name", "Short", "Text");   // locales/en/global.json templates
        content.SetLocale("en", "trading", "node_" + traderId, namesJObject);
        content.AddTrader(traderJObject, assortJObject);           // traders/ + assort/
        content.AddQuest(questJObject);                            // quests/
        content.AddLocation("mymap", locationJObject);             // static/locations.json
        content.Patch("static/items.json", patch);                 // any merged file
        content.AddFile("res/trader/me.png", bytes);               // any whole file
        var items = content.Read("static/items.json");             // the data as it is now
    }

    // the server is up
    public override void OnStart(ServerApi api)
    {
        api.AddRoute("GET", "/mymod/info/{id}", (request, session, param) =>
        {
            api.Respond(session, new { id = param["id"] });   // {err:0, errmsg:null, data} compressed, as the game expects
            return true;                                      // false = let the next handler / the server's route answer
        });
        api.AddResponseFilter("/client/globals", (url, sessionId, json) => json /* changed JSON, or null to keep */);
        ServerEvents.RaidEnded += (sessionId, status, online) => api.Info($"{sessionId}: {status}");
        api.AddCommand("mycommand", EPerms.Admin, "mycommand <arg>", (ctx, args) => ctx.Reply("done"));
        var settings = api.Config("settings.json", new MySettings());   // Mods/<guid>/server/settings.json
    }

    public override void OnStop() { }   // server stopping or !reload
}
```

Mod routes are checked before the server's own (the same URL overrides a built-in route). A route or filter that throws
fails only that request (logged); a mod whose `OnContent` / `OnStart` throws shows the error in the admin mod list.

**ServerApi**: `AddRoute`, `AddResponseFilter`, `Respond`, `RespondError`, `Body(request)`, `SessionId(session)`,
`Data(relative)` (game data as served), `Profile(sessionId)` / `SaveProfile`, `SystemMessage`, `TraderMail`,
`AddCommand`, `Config<T>`, `Info` / `Warn` / `Error`.

**ServerEvents** (session ids are account ids): `PlayerLogin`, `PlayerLogout`, `ProfileCreated`, `ProfileRequested`,
`RaidJoining`, `RaidEnding` / `RaidEnded` (status, online), `MatchStarted` / `MatchEnded`, `TraderTrade` (bought,
roubles), `QuestStatus` ("Started" / "Success" / "Fail"), `ItemsAction` (inventory action name, before it applies),
`Tick` (every minute), `StaffNotice`. A handler that throws is logged; the others still run.

## Client: content (client/)

The game downloads a mod's `client/` folder into `BepInEx/plugins/<guid>/` (game servers get its `bundles/` from the
server before a raid). Read at start (`EFT.Reconstruction.ModContentRecon`):

```
client/bundles/<bundle path>        asset bundles: an item's Prefab.path (or a map's scene bundle) is looked up here
                                    before StreamingAssets/Windows. Lowercase paths under assets/content/mods/<guid>/...;
                                    each bundle self-contained (Unity 5.3.6, StandaloneWindows64, ChunkBasedCompression,
                                    D3D9 shaders; the asset inside named after the bundle path - the SDK does this)
client/icons/items/<template id>.png an item icon instead of the rendered one
client/icon_overrides.json          icon poses (StreamingAssets/Reconstruction/icon_overrides.json format)
```

## Server-defined skills

`data/configs/skill_definitions.json` (merged by `Id`): `{"Skills": [ ...client SkillConfigRecon.Skill objects in
JsonUtility form: Id (2000 and up), Key, Class (0 Physical .. 4 Mental), Experience, Bonuses, Values, CodeClass... ]}`;
`data/res/skills/<id>.png` its icon (served as files/skill/icon/<id>.png); `data/locales/<lang>/skills.json` its texts
(`"<id>"`, `"<id>Description"`); `data/configs/skill_trading.json` `{"custom": ["<id>"]}` so the server accepts it. The
game loads them with the item templates, before the profile (their progress is kept), no recompile. A skill's code:
a `CustomSkillRecon` class in a client mod DLL, `CodeClass` = its full name.

## Client code: IReconModV2 and ReconApi

A client mod DLL (in `client/`, .NET 3.5, referencing the game's `Assembly-CSharp.dll`, `UnityEngine.dll`,
`UnityEngine.Networking.dll`) with a public class implementing `IReconModV2` (or the older `IReconMod`), or a BepInEx
plugin - both use `EFT.Reconstruction.ReconApi`:

```csharp
public class MyMod : IReconModV2
{
    public void OnLoad(ReconModContext ctx)          // ctx.Guid, ctx.Folder, ctx.PathOf, ctx.LoadSprite, ctx.Log
    {
        ReconApi.LoginDone += () => { };             // once per login
        ReconApi.TemplatesReady += () => { };        // item templates (mods' too) are in
        ReconApi.ProfileReady += () => { };
        ReconApi.RaidStarted += (location, online) => { };
        ReconApi.RaidEnded += (location, status) => { };
        ReconApi.PlayerSpawned += player => { };     // every player of the raid: local, bots, others
        ReconApi.PlayerDied += player => { };
        ReconApi.PlayerDamaged += (player, damage, part) => { };
        ReconApi.AddConsoleCommand("^mycommand$", match => ReconApi.Notify("hello"));
    }
    public void OnUnload() { }
}
```

Also: `ReconApi.LocalPlayer`, `IsGameServer`, `ItemTemplate(id)`, `Text(key)`, `Notify(text)`, `Run(coroutine)`,
`Request(path, done)` / `Request<T>(path, body, done)` (the server with the player's session), `RegisterBundle`,
`SetItemIcon`, `SetSkillIcon`, `LoadSprite`. Handlers that throw are logged; the game goes on.

## The older IPlugin

`IPlugin` (Name, Author, Version, Description, Dependencies, Initialize, HttpRequest, ShutDown) still loads from
`Plugins/*.dll` and `Mods/<guid>/server/`. Plugins are called in dependency order until one returns true from
`HttpRequest`; `session.HttpParam`, `LastRequest()` and `CurrentUrl` are set before they run. New mods should use
IServerMod (routes with parameters, response filters, content, events).

## Examples

`Tools/ModExamples/` (README there): `com.recon.example.content` (no code: an item with its own model bundle and
icon, a trader selling it, a server-defined skill with its own icon), `com.recon.example.servermod` (IServerMod:
content patches in code, a route, a response filter, events, a command), `com.recon.example.clientapi` (IReconModV2
with ReconApi events and a console command), and the older client examples.
Build with `Tools/ModExamples/build_examples.ps1` (after `dotnet build TarkovAlphaServer/ServerLib/ServerLib.csproj -o
Build/ServerCheck`).
