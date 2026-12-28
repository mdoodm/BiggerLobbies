using System;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

namespace BiggerLobbies.Integrations;

// Since 0.4.7: one "invite" click produced TWO Steam lobbies. The host ended up
// tracking the second one while friends joined the first, so they never saw each
// other and the host's "join game" message never reached them.
// We allow only one SteamMatchmaking.CreateLobby while one is pending or open, and
// defer the invite overlay until the lobby actually exists.
[HarmonyPatch]
public static class LobbyDedupePatches
{
    private static float _pendingSince = -1f;          // Time.realtimeSinceStartup of the pending create
    private const float PendingTimeout = 15f;
    private static float _inviteArmedAt;                // when the deferred invite was requested
    private static bool _openInviteWhenReady;
    private static SteamLobbyService? _service;

    // Takes a lambda so the message is only built when the diagnostic log is on.
    private static void Log(Func<string> s) { if (Utils.Log.Verbose) Utils.Log.Info($"[diag] {s()}"); }

    private static bool CreatePending =>
        _pendingSince >= 0f && Time.realtimeSinceStartup - _pendingSince < PendingTimeout;

    /// <summary>When the game's own pending CreateLobby was made, or -1 when there isn't one.</summary>
    internal static float GameCreateSince => CreatePending ? _pendingSince : -1f;

    private static bool ServiceInLobby()
    {
        try { return _service != null && _service.IsInLobby; } catch { return false; }
    }

    /// <summary>Tells the game its lobby creation is over (it hides Invite and shows a spinner until then).</summary>
    internal static void ClearCreationInProgress()
    {
        try
        {
            var lobby = Singleton<Lobby>.Instance;
            if (lobby != null) lobby.IsLobbyCreationInProgress = false;
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't clear the lobby creation state: {e.Message}"); }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.Initialize))]
    private static void Svc_Initialize_Postfix(SteamLobbyService __instance) => _service = __instance;

    [HarmonyPrefix, HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.CreateLobby))]
    private static bool Steam_CreateLobby_Prefix(ELobbyType eLobbyType, int cMaxMembers, ref SteamAPICall_t __result)
    {
        if (CrossBranchLobby.Creating) return true;   // the second lobby, made on purpose next to the main one
        if (CreatePending || ServiceInLobby())
        {
            Log(() => $"Steam.CreateLobby BLOCKED duplicate (pending={CreatePending} inLobby={ServiceInLobby()})");
            __result = SteamAPICall_t.Invalid;
            // The game marked a creation as started before this call. With a lobby already open no
            // answer will come to clear it, and the invite button would stay hidden.
            if (!CreatePending) ClearCreationInProgress();
            return false;
        }
        _pendingSince = Time.realtimeSinceStartup;
        Log(() => $"Steam.CreateLobby type={eLobbyType} max={cMaxMembers}");
        return true;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.LobbyCreated))]
    private static void Svc_OnLobbyCreated_Postfix(LobbyCreated_t result)
    {
        if (CrossBranchLobby.Handling) return;
        _pendingSince = -1f;
        // A failed create must not leave the deferred invite armed for the next lobby we enter.
        if (result.m_eResult != EResult.k_EResultOK) _openInviteWhenReady = false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.OpenInviteUI))]
    private static bool Svc_OpenInviteUI_Prefix(SteamLobbyService __instance)
    {
        _service = __instance;
        bool inLobby = __instance.IsInLobby;
        Log(() => $"Svc.OpenInviteUI inLobby={inLobby} pending={CreatePending}");
        if (inLobby)
        {
            if (CrossBranchLobby.RedirectInvite()) return false; // the main lobby is full (large lobbies)
            // The game's own version refuses from 4 members up, so open the dialog here.
            var lobby = __instance._lobbySteamID;
            if (__instance.PlayerCount >= LobbySize.MaxPlayers) MelonLogger.Warning("Lobby already at max capacity!");
            else SteamFriends.ActivateGameOverlayInviteDialog(lobby);
            return false;
        }

        // Not in a lobby yet: create one (once) and open the overlay when we've entered it.
        _openInviteWhenReady = true;
        _inviteArmedAt = Time.realtimeSinceStartup;
        if (!CreatePending)
        {
            AlwaysHostLobby.CancelAbandon();
            try { __instance.CreateLobby(LobbySize.MaxPlayers); }
            catch (Exception e) { MelonLogger.Error($"CreateLobby from OpenInviteUI failed: {e}"); }
        }
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.LobbyEntered))]
    private static void Svc_OnLobbyEntered_Postfix(SteamLobbyService __instance)
    {
        if (CrossBranchLobby.Handling) return;
        _pendingSince = -1f;
        if (!_openInviteWhenReady) return;
        _openInviteWhenReady = false;
        // Only for a lobby we own, and only if the request is still fresh.
        if (!__instance.IsHost || Time.realtimeSinceStartup - _inviteArmedAt > PendingTimeout) return;
        try
        {
            Log(() => $"Opening deferred invite overlay for lobby {__instance._lobbySteamID.m_SteamID}");
            __instance.OpenInviteUI();
        }
        catch (Exception e) { MelonLogger.Error($"Deferred OpenInviteUI failed: {e}"); }
    }

    // Extra logging of the raw Steam calls.
    [HarmonyPrefix, HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.JoinLobby))]
    private static void Steam_JoinLobby(CSteamID steamIDLobby) => Log(() => $"Steam.JoinLobby {steamIDLobby.m_SteamID}");

    [HarmonyPrefix, HarmonyPatch(typeof(SteamMatchmaking), nameof(SteamMatchmaking.LeaveLobby))]
    private static void Steam_LeaveLobby(CSteamID steamIDLobby)
    {
        _openInviteWhenReady = false;
        Log(() => $"Steam.LeaveLobby {steamIDLobby.m_SteamID}");
    }

    [HarmonyPrefix, HarmonyPatch(typeof(SteamFriends), nameof(SteamFriends.ActivateGameOverlayInviteDialog))]
    private static void Steam_InviteDialog(CSteamID steamIDLobby) => Log(() => $"Steam.ActivateGameOverlayInviteDialog {steamIDLobby.m_SteamID}");
}
