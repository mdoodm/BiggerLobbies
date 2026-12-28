using System;
using HarmonyLib;
using MelonLoader;

namespace BiggerLobbies.Integrations;

// The Steam lobby chat carries this mod's own messages: kick notices (KickNotice) and which
// mods a player has (ModHandshake). The game stopped using the chat in 0.4.9 and no longer
// listens to it, so listen here. Registered when the game sets up its own Steam callbacks.
[HarmonyPatch]
public static class LobbyChat
{
    private static Callback<LobbyChatMsg_t>? _callback;   // kept alive: a collected callback stops firing

    [HarmonyPostfix, HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.Initialize))]
    private static void Initialize_Postfix()
    {
        if (_callback != null) return;
        try
        {
            _callback = Callback<LobbyChatMsg_t>.Create(
                (Callback<LobbyChatMsg_t>.DispatchDelegate)((LobbyChatMsg_t m) => OnMessage(m)));
        }
        catch (Exception e) { MelonLogger.Error($"Couldn't listen to the lobby chat; kick notices and mod checks won't be read: {e}"); }
    }

    private static void OnMessage(LobbyChatMsg_t m)
    {
        if (Utils.Log.Verbose) Utils.Log.Info($"[diag] lobby chat: lobby={m.m_ulSteamIDLobby} from={m.m_ulSteamIDUser}");
        KickNotice.OnChat(m);
        ModHandshake.OnChat(m);
    }
}
