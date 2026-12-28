using System;
using System.Collections;
using HarmonyLib;
using MelonLoader;

namespace BiggerLobbies.Integrations;

// Let players join a game that has already started, without them installing the mod.
//
// A vanilla client entering the Steam lobby first fills a 4-slot member array
// (SteamLobbyService._players). With 5+ members that throws, so it never gets to the part of
// LobbyEntered that connects it. It still connects when it hears the lobby's data changed
// (OnLobbyDataUpdate reads "lobbyState", sees InGame and joins). Fix: as host, change an
// unrelated lobby data key when someone enters while the game is loaded, so Steam sends that
// event to everyone. It's safe to repeat: clients only act when the state differs from the
// one they already have, so players in the game ignore it and nobody loads twice.
//
// One case this can't fix: a client without the mod that was in a running game before, in the
// same session of Schedule I, still remembers InGame and ignores the event. Restarting their
// game clears it.
public static class LateJoinFix
{
    private static MelonPreferences_Entry<bool>? _enabled;
    private static bool _pending;
    public static bool Enabled => _enabled?.Value ?? true;
    private static float _lastSend = -999f;
    private const float FirstDelay = 2f;   // let the newcomer finish entering the lobby
    private const float MinSpacing = 5f;
    private const string RefreshKey = "bl_refresh";   // the game doesn't read it; only the change matters
    private static int _refresh;

    public static void Init(MelonPreferences_Category cat)
    {
        _enabled = cat.CreateEntry("LateJoinEnabled", true, "Late join enabled",
            "As host, let players join a game that has already started (refreshes the lobby's data when someone joins).");
    }

    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.PlayerEnterOrLeave))]
    private static class PlayerEnterOrLeavePatch
    {
        private static void Postfix(SteamLobbyService __instance, LobbyChatUpdate_t result)
        {
            try
            {
                if (CrossBranchLobby.Handling) return;   // extra lobbies refresh their own
                if (_enabled == null || !_enabled.Value || !__instance.IsHost) return;
                if ((result.m_rgfChatMemberStateChange & 0x1u) == 0) return; // 1 = member entered
                var load = Singleton<LoadManager>.Instance;
                if (load == null || !load.IsGameLoaded) return;              // only mid-game
                if (_pending) return;                                        // one send covers a burst of joins
                _pending = true;
                MelonCoroutines.Start(RefreshSoon(__instance));
            }
            catch (Exception e) { MelonLogger.Error($"Late join check failed: {e}"); }
        }
    }

    private static IEnumerator RefreshSoon(SteamLobbyService svc)
    {
        float now = UnityEngine.Time.realtimeSinceStartup;
        float sendAt = Math.Max(now + FirstDelay, _lastSend + MinSpacing);
        while (UnityEngine.Time.realtimeSinceStartup < sendAt) yield return null;
        _pending = false;

        try
        {
            if (!svc.IsHost || !svc.IsInLobby) yield break;
            _lastSend = UnityEngine.Time.realtimeSinceStartup;
            Refresh(svc._lobbySteamID);
            Utils.Log.Info($"Player joined mid-game ({svc.PlayerCount} in lobby); refreshed the lobby data so they can connect");
        }
        catch (Exception e) { MelonLogger.Error($"Late join refresh failed: {e}"); }
    }

    /// <summary>Makes Steam tell every member of a lobby you own that its data changed.</summary>
    internal static void Refresh(CSteamID lobby) => SteamMatchmaking.SetLobbyData(lobby, RefreshKey, (++_refresh).ToString());
}
