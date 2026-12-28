using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using MelonLoader;
using UnityEngine;

namespace BiggerLobbies.Integrations;

// Steam doesn't let a host remove anyone from a Steam lobby, so a kicked player used to
// drop out of the game but stay in the lobby with "Authentication Error".
//
// Host: before disconnecting someone, post a short notice in the lobby's own chat
// ("bl1|kick|<steam id>|<kind>|<seconds>", plus "|<reason>" for a ban with a reason) and
// wait a moment so it arrives first.
// Players the host removed are also hidden from the host's lobby screen until they
// leave or rejoin the Steam lobby, or the host lets them in again; banned players stay hidden.
//
// Client with this mod: a notice from the lobby owner naming us takes us back to the
// main menu with a clear popup and leaves the lobby. Vanilla clients never see it: the game
// doesn't read the lobby chat (since 0.4.9), so LobbyChat listens for it here.
[HarmonyPatch]
public static class KickNotice
{
    public enum Kind { Kick, Ban, Whitelist }

    private const string Prefix = "bl1|kick|";
    public const float DisconnectDelay = 1.5f;
    public const float QuickDelay = 0.5f;   // refused at first login: nothing else is in flight

    // --- Host ------------------------------------------------------------------

    private static readonly HashSet<ulong> _hidden = new();
    private static readonly Dictionary<ulong, float> _lastSent = new();
    private static readonly Queue<float> _sentTimes = new();
    private const int RateMax = 6;
    private const float RateWindow = 10f;

    /// <summary>True for players the host removed this session, or has banned.</summary>
    public static bool IsHidden(ulong id) => id != 0 && (_hidden.Contains(id) || BanList.IsBanned(id));

    /// <summary>Tells the player (if they have the mod) why, hides them, then disconnects this connection after the delay.</summary>
    public static void Remove(NetworkConnection? conn, ulong steamId, Kind kind, TimeSpan? length = null, string reason = "", float delay = DisconnectDelay, bool bypassCap = false)
    {
        Send(steamId, kind, length, reason, bypassCap);
        Hide(steamId);
        if (conn != null) MelonCoroutines.Start(DisconnectLater(conn, delay));
    }

    private static IEnumerator DisconnectLater(NetworkConnection conn, float delay)
    {
        yield return new WaitForSecondsRealtime(delay);
        try { if (conn.IsActive) conn.Disconnect(true); }
        catch (Exception e) { MelonLogger.Warning($"Couldn't disconnect player: {e.Message}"); }
    }

    /// <summary>Posts the notice in the lobby chat. Repeats for the same player are spaced out.</summary>
    public static void Send(ulong steamId, Kind kind, TimeSpan? length = null, string reason = "", bool bypassCap = false)
    {
        try
        {
            if (steamId == 0 || !HostLobby.TryGet(out var lobby)) return;
            float now = Time.realtimeSinceStartup;
            if (_lastSent.TryGetValue(steamId, out float last) && now - last < 3f) return;
            // Global cap, so a flood of refused logins can't spam the lobby chat.
            // Host-initiated bulk actions (bypassCap) are not login-triggered, so they aren't capped or counted.
            if (!bypassCap)
            {
                while (_sentTimes.Count > 0 && now - _sentTimes.Peek() > RateWindow) _sentTimes.Dequeue();
                if (_sentTimes.Count >= RateMax)
                {
                    Utils.Log.Info($"Notice rate limit reached: no {kind} notice sent for {steamId}");
                    return;
                }
                _sentTimes.Enqueue(now);
            }
            _lastSent[steamId] = now;
            long secs = length.HasValue ? (long)Math.Max(1, length.Value.TotalSeconds) : -1;
            // The lobby chat is readable by every member, so the host's free-text ban reason
            // stays out of it; the kind and length are all the banned player's popup needs.
            // (Receivers still accept an optional 4th field from older versions of the mod.)
            var bytes = Encoding.ASCII.GetBytes($"{Prefix}{steamId}|{kind.ToString().ToLowerInvariant()}|{secs}");
            var buf = Shim.Bytes(bytes.Length + 1);
            for (int i = 0; i < bytes.Length; i++) buf[i] = bytes[i];
            SteamMatchmaking.SendLobbyChatMsg(lobby, buf, buf.Length);
            Utils.Log.Info($"Sent {kind} notice to {steamId}");
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't send the kick notice: {e.Message}"); }
    }

    // Printable ASCII only, no '|', so the notice stays one short line every client can split.
    private static string Ascii(string? s)
    {
        var sb = new StringBuilder();
        foreach (char c in s ?? "") if (c >= 32 && c < 127 && c != '|') sb.Append(c);
        var r = sb.ToString().Trim();
        return r.Length > 60 ? r.Substring(0, 60) : r;
    }

    /// <summary>Shows a player on the lobby screen again; called when the host lets them in (StaleAuthFix).</summary>
    public static void Unhide(ulong steamId)
    {
        try
        {
            if (steamId == 0 || !_hidden.Remove(steamId)) return;
            try { HostLobby.Service()?.UpdateLobbyMembers(); } catch { }
            LobbyHarmonyPatches.RefreshLobbyScreen();
            Utils.Log.Info($"{steamId} was let in again; showing them on the lobby screen");
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't show a rejoined player again: {e.Message}"); }
    }

    private static void Hide(ulong steamId)
    {
        if (steamId == 0) return;
        _hidden.Add(steamId);
        try { HostLobby.Service()?.UpdateLobbyMembers(); } catch { }
        LobbyHarmonyPatches.RefreshLobbyScreen();
    }

    // Drop hidden players from the member list the lobby screen and counts read.
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.UpdateLobbyMembers))]
    private static void UpdateLobbyMembers_Postfix(SteamLobbyService __instance)
    {
        try
        {
            if (_hidden.Count == 0 && BanList.Bans.Count == 0) return;
            if (!HostLobby.TryGet(out _)) return;
            var p = __instance._players;
            if (p == null) return;
            int w = 0;
            for (int r = 0; r < p.Length; r++)
            {
                var id = p[r];
                if (id.m_SteamID != 0 && IsHidden(id.m_SteamID)) continue;
                p[w++] = id;
            }
            for (; w < p.Length; w++) p[w] = default;
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't hide removed players: {e.Message}"); }
    }

    // Anyone who leaves or joins the Steam lobby again starts fresh (bans still apply).
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SteamLobbyService), nameof(SteamLobbyService.PlayerEnterOrLeave))]
    private static void PlayerEnterOrLeave_Prefix(LobbyChatUpdate_t result)
    {
        try { _hidden.Remove(result.m_ulSteamIDUserChanged); } catch { }
    }

    // --- Client ----------------------------------------------------------------

    private static MainMenuPopup.Data? _notice;
    private static string _title = "", _text = "";
    private static float _noticeAt = -999f;
    private static bool Recent => _notice != null && Time.realtimeSinceStartup - _noticeAt < 30f;

    // From LobbyChat, for every chat message in a lobby we're in.
    internal static void OnChat(LobbyChatMsg_t result)
    {
        try
        {
            var lobby = new CSteamID(result.m_ulSteamIDLobby);
            ulong me = SteamUser.GetSteamID().m_SteamID;
            ulong owner = SteamMatchmaking.GetLobbyOwner(lobby).m_SteamID;
            if (result.m_ulSteamIDUser != owner || owner == me) return; // only the host's word counts

            var buf = Shim.Bytes(256);
            int n = SteamMatchmaking.GetLobbyChatEntry(lobby, (int)result.m_iChatID, out _, buf, buf.Length, out _);
            if (n <= Prefix.Length) return;
            if (n > buf.Length) n = buf.Length;
            var bytes = new byte[n];
            for (int i = 0; i < n; i++) bytes[i] = buf[i];
            string msg = Encoding.ASCII.GetString(bytes).TrimEnd('\0');
            if (!msg.StartsWith(Prefix, StringComparison.Ordinal)) return;

            var parts = msg.Substring(Prefix.Length).Split('|');
            if (parts.Length < 3 || !ulong.TryParse(parts[0], out ulong target) || target != me) return;
            long.TryParse(parts[2], out long secs);
            if (secs > 3650L * 86400) secs = 3650L * 86400;   // a ban is never longer than ten years
            Show(parts[1], secs, SafeName(owner), parts.Length >= 4 ? Ascii(parts[3]) : "");
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't read a lobby message: {e.Message}"); }
    }

    private static string SafeName(ulong id)
    {
        try { var n = SteamFriends.GetFriendPersonaName(new CSteamID(id)); if (!string.IsNullOrEmpty(n)) return n; } catch { }
        return "The host";
    }

    private static string Span(long secs)
    {
        if (secs < 0) return "permanently";
        var t = TimeSpan.FromSeconds(secs);
        if (t.TotalMinutes < 60) return $"for {Math.Max(1, Math.Ceiling(t.TotalMinutes))} min";
        if (t.TotalHours < 48) return $"for {Math.Ceiling(t.TotalHours)} h";
        return $"for {Math.Ceiling(t.TotalDays)} days";
    }

    private static void Show(string kind, long secs, string host, string reason)
    {
        switch (kind)
        {
            case "ban":
                _title = "Banned from this lobby";
                _text = reason.Length > 0 ? $"{host} banned you {Span(secs)}: {reason}." : $"{host} banned you {Span(secs)}.";
                break;
            case "whitelist":
                _title = "Not on the whitelist";
                _text = $"{host} only lets in players on their whitelist. Ask them to add you, then join again.";
                break;
            default:
                _title = "Kicked by the host";
                _text = $"{host} removed you from the game. You can join again.";
                break;
        }
        _notice = new MainMenuPopup.Data(_title, _text, true);
        _noticeAt = Time.realtimeSinceStartup;
        MelonLogger.Warning($"{_title}: {_text}");

        try
        {
            var lm = Singleton<LoadManager>.Instance;
            if (lm != null && lm.IsGameLoaded && !lm.IsLoading)
            {
                lm.ExitToMenu(false); // leaves the lobby too
                MelonCoroutines.Start(ShowInMenu(_notice));
                return;
            }
            // The failed load returns to the menu; its popup is replaced below, or ours opens after it.
            if (lm != null && lm.IsLoading) { MelonCoroutines.Start(ShowInMenu(_notice)); return; }
            try { Singleton<Lobby>.Instance?.LeaveLobby(); } catch { }
            Singleton<MainMenuPopup>.Instance?.Open(_notice);
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't return to the menu: {e.Message}"); }
    }

    // The game can only queue its own popups for the menu (0.4.9), so wait for the menu here.
    private static IEnumerator ShowInMenu(MainMenuPopup.Data notice)
    {
        float deadline = Time.realtimeSinceStartup + 60f;
        while (Time.realtimeSinceStartup < deadline)
        {
            yield return null;
            bool ready = false;
            try
            {
                if (_notice != notice) yield break;   // already shown in place of an error popup, or replaced
                var lm = Singleton<LoadManager>.Instance;
                ready = lm != null && !lm.IsLoading && !lm.IsGameLoaded
                    && UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "Menu";
                if (ready) Singleton<MainMenuPopup>.Instance?.Open(notice);
            }
            catch (Exception e) { MelonLogger.Warning($"Couldn't show the host's notice: {e.Message}"); yield break; }
            if (ready) yield break;
        }
    }

    // The disconnect that follows makes the game show its own error popup
    // ("Authentication Error"). Show the host's reason instead, once, and only in place of
    // an error popup, so later ordinary popups are left alone.
    [HarmonyPrefix]
    [HarmonyPatch(typeof(MainMenuPopup), nameof(MainMenuPopup.Open), new[] { typeof(MainMenuPopup.Data) })]
    private static void Open_Data_Prefix(ref MainMenuPopup.Data data)
    {
        try
        {
            if (!Recent || data == null || data.Title == _title || !data.IsBad) return;
            data = _notice!;
            _notice = null;
        }
        catch (Exception e) { MelonLogger.Warning($"Couldn't replace the error popup: {e.Message}"); }
    }

    [HarmonyPrefix]
    [HarmonyPatch(typeof(MainMenuPopup), nameof(MainMenuPopup.Open), new[] { typeof(string), typeof(string), typeof(bool) })]
    private static void Open_Text_Prefix(ref string title, ref string description, ref bool isBad)
    {
        if (!Recent || title == _title || !isBad) return;
        title = _title; description = _text;
        _notice = null;
    }
}
