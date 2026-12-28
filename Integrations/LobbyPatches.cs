using System;
using HarmonyLib;
using MelonLoader;
using UnityEngine;
using UnityEngine.UI;
using static BiggerLobbies.Utils.Constants;

namespace BiggerLobbies.Integrations;

// The Steam lobby logic is in SteamLobbyService (since game 0.4.7); 0.4.9 renamed its
// callbacks and gave the lobby screen its own slot type and a translated title.
[HarmonyPatch]
public static class LobbyHarmonyPatches
{
    // --- Lobby ---------------------------------------------------------------

    // NOTE: Lobby.PlayerLimit must NOT be written: it is a compile-time
    // constant in IL2CPP and il2cpp_field_static_set_value crashes the game.

    // The game's own invite check uses the constant limit, so replace it.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(Lobby), nameof(Lobby.TryOpenInviteInterface))]
    private static bool Lobby_TryOpenInviteInterface_Prefix(Lobby __instance)
    {
        try
        {
            // Not in a lobby yet, or below the vanilla limit: let the game do its
            // normal flow (it creates the lobby and opens the invite once it exists).
            // Creating the lobby ourselves here produced two lobbies.
            if (!__instance.IsInLobby || __instance.PlayerCount < VANILLA_LIMIT)
                return true;

            if (__instance.PlayerCount >= LobbySize.MaxPlayers)
            {
                MelonLogger.Warning("Lobby already at max capacity!");
                return false;
            }

            // In a lobby and past the vanilla 4-player limit: open the invite UI directly.
            var svc = __instance._lobbyService.As<SteamLobbyService>();
            if (svc == null) return true;
            svc.OpenInviteUI();
            return false;
        }
        catch (Exception e)
        {
            MelonLogger.Error($"Failed to patch TryOpenInviteInterface: {e}");
            return true;
        }
    }

    // --- SteamLobbyService ----------------------------------------------------

    private static void EnsurePlayersArray(SteamLobbyService svc)
    {
        // Sized for Steam's cap, not our own MaxPlayers: a host can run a bigger lobby than
        // this machine's setting, and the game writes _players[i] for every member unchecked.
        var players = svc._players;
        if (players != null && players.Length >= LobbySize.SteamMax) return;
        var arr = Shim.SteamIds(LobbySize.SteamMax);
        if (players != null)
            for (int i = 0; i < players.Length; i++) arr[i] = players[i];
        svc._players = arr;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.Initialize))]
    private static void Service_Initialize_Postfix(SteamLobbyService __instance)
    {
        try { EnsurePlayersArray(__instance); }
        catch (Exception e) { MelonLogger.Error($"Failed to resize players array: {e}"); }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.UpdateLobbyMembers))]
    private static void Service_UpdateLobbyMembers_Prefix(SteamLobbyService __instance)
    {
        try { EnsurePlayersArray(__instance); }
        catch (Exception e) { MelonLogger.Error($"Failed to resize players array: {e}"); }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.CreateLobby))]
    private static void Service_CreateLobby_Prefix(SteamLobbyService __instance, ref int maxPlayers)
    {
        if (maxPlayers < LobbySize.MaxPlayers) maxPlayers = LobbySize.MaxPlayers;
        maxPlayers = LobbySize.SteamLimit(maxPlayers);   // past 250, overflow lobbies take the rest
        try { EnsurePlayersArray(__instance); }
        catch (Exception e) { MelonLogger.Error($"Failed to resize players array: {e}"); }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.LobbyCreated))]
    private static void Service_OnLobbyCreated_Postfix(LobbyCreated_t result)
    {
        try
        {
            if (CrossBranchLobby.Handling) return;   // it copies the main lobby's limits itself
            if (result.m_eResult != EResult.k_EResultOK) return;
            var id = new CSteamID(result.m_ulSteamIDLobby);
            string n = LobbySize.MaxPlayers.ToString();
            SteamMatchmaking.SetLobbyMemberLimit(id, LobbySize.SteamLimit(LobbySize.MaxPlayers));
            SteamMatchmaking.SetLobbyData(id, "max_players", n);
            SteamMatchmaking.SetLobbyData(id, "num_slots", n);
            Utils.Log.Info($"Lobby {result.m_ulSteamIDLobby} created with {LobbySize.MaxPlayers} slots");
        }
        catch (Exception e) { MelonLogger.Error($"Failed to set lobby limits: {e}"); }
    }

    // --- LobbyInterface (UI) ---------------------------------------------------

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LobbyInterface), nameof(LobbyInterface.Start))]
    private static void LobbyInterface_Start_Postfix(LobbyInterface __instance)
    {
        try { ExpandSlots(__instance); }
        catch (Exception e) { MelonLogger.Error($"Failed to expand lobby UI: {e}"); }
    }

    private static LobbyInterface? _ui;

    /// <summary>After a live lobby size change: add slots if needed and redraw the lobby screen.</summary>
    public static void RefreshLobbyScreen()
    {
        try
        {
            if (_ui == null || _ui.WasCollected) return;
            ExpandSlots(_ui);
            _ui.UpdatePlayers();
            _ui.UpdateButtons();
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't refresh the lobby screen: {e.Message}"); }
    }

    private static void ExpandSlots(LobbyInterface ui)
    {
        _ui = ui;
        // Start from the game's own slots: the row holds other things too (Invite, a spinner).
        var slots = ui.PlayerSlots;
        int existing = slots?.Length ?? 0;
        if (slots == null || existing == 0 || slots[existing - 1] == null) { MelonLogger.Warning("Lobby UI has no player slot to clone"); return; }
        var template = slots[existing - 1].gameObject;
        var row = template.transform.parent;
        var grid = row.GetComponent<GridLayoutGroup>();
        if (grid == null) { MelonLogger.Error("Could not find GridLayoutGroup in LobbyInterface"); return; }

        // One slot per place in this Steam lobby; overflow lobbies don't show on this screen.
        int want = LobbySize.SteamLimit(LobbySize.MaxPlayers);
        if (want > existing)
        {
            var all = Shim.Slots(want);
            for (int i = 0; i < existing; i++) all[i] = slots[i];
            for (int i = existing; i < want; i++)
            {
                var go = UnityEngine.Object.Instantiate(template, row);
                go.name = $"BiggerLobbies slot {i + 1}";
                all[i] = go.GetComponent<LobbyEntryUI>();
            }
            // The game keeps its slots in reverse in the row. Put them in order, first player first.
            int at = int.MaxValue;
            for (int i = 0; i < existing; i++) at = Math.Min(at, all[i].transform.GetSiblingIndex());
            for (int i = 0; i < want; i++) all[i].transform.SetSiblingIndex(at + i);
            ui.PlayerSlots = all;
        }

        LobbySize.RememberGrid(grid, ui.InviteButton);
        UpdateTitle(ui);
        try { ui.UpdateUI(); } catch { }
    }

    private static void UpdateTitle(LobbyInterface ui, int hidden = 0, int fake = 0)
    {
        var title = ui._lobbyTitle;
        if (ui.Lobby == null || title == null) return;
        string more = hidden > 0 ? $" +{hidden}" : "";
        string test = fake > 0 ? " [test]" : "";
        if (LobbySize.MaxPlayers > LobbySize.Tested)
        {
            var text = title.GetComponent<TextMeshProUGUI>();
            if (text != null) text.enableWordWrapping = false;
        }
        // The title is a translated "Lobby ({Current}/{Capacity})"; fill in its placeholders so it
        // stays in the player's language. The extras go inside the brackets.
        title.SetReplacement("Current", (ui.Lobby.PlayerCount + fake).ToString());
        title.SetReplacement("Capacity", $"{LobbySize.MaxPlayers}{more}{test}");
    }

    private static int CountActive(SlotArray? slots)
    {
        int n = 0;
        if (slots != null)
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] != null && slots[i].gameObject.activeSelf) n++;
        return n;
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LobbyInterface), nameof(LobbyInterface.UpdatePlayers))]
    private static void LobbyInterface_UpdatePlayers_Postfix(LobbyInterface __instance)
    {
        try
        {
            int hidden = 0, fake = 0, unshownFake = 0;
            try
            {
                var slots = __instance.PlayerSlots;
                if (LobbySize.FakePlayers > 0)
                {
                    int before = CountActive(slots);
                    fake = LobbySize.ShowFakePlayers(slots);
                    unshownFake = fake - (CountActive(slots) - before); // more fakes than slots
                }
                hidden = LobbySize.FitRow(slots) + unshownFake;
            }
            catch (Exception e) { MelonLogger.Error($"Failed to fit lobby row: {e}"); }
            UpdateTitle(__instance, hidden, fake);
        }
        catch (Exception e) { MelonLogger.Error($"Failed to update lobby title: {e}"); }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(LobbyInterface), nameof(LobbyInterface.UpdateButtons))]
    private static void LobbyInterface_UpdateButtons_Postfix(LobbyInterface __instance)
    {
        try
        {
            // Before a lobby exists IsHost is false; leave the game's own visibility alone then.
            if (__instance.Lobby == null || __instance.InviteButton == null || !__instance.Lobby.IsInLobby) return;
            // Same checks as the game's CanCurrentlyInvite, with our size instead of its 4.
            var lobby = __instance.Lobby;
            __instance.InviteButton.gameObject.SetActive(lobby.IsHost && lobby.PlayerCount < LobbySize.MaxPlayers
                && !lobby.IsLobbyCreationInProgress && !lobby.IsLobbyJoinInProgress);
        }
        catch (Exception e) { MelonLogger.Error($"Failed to patch UpdateButtons: {e}"); }
    }
}
