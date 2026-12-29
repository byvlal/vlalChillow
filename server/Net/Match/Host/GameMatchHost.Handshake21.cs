using LiteNetLib;
using StandChillow.LanServer.Diagnostics;
using StandChillow.LanServer.Net.Lobby;
using StandChillow.LanServer.Net.Match;
using StandChillow.LanServer.Net.Match.Host;

namespace StandChillow.LanServer.Net;

public sealed partial class GameMatchHost
{
    private void HandleHandshake21(NetPeer peer, LobbyReader body, byte[] raw)
    {
        if (Diag.LogVerbose)
            DumpCapture("match_rx_Handshake21Request", raw);
        var req = Match21Handshake.ParseRequestBody(body);
        Console.WriteLine(
            $"[match-host] Handshake21Request appId='{req.AppId}' userId='{req.UserId}' " +
            $"proto={req.ProtocolVersion} authTokenLen={req.AuthToken.Length} remaining={body.Remaining}");

        if (!_peers.TryGetValue(peer, out var st))
            st = _peers[peer] = new MatchPeerState();

        var result = Match21Handshake.EvaluateRequest(req, st.Handshaken);
        if (result == HandshakeResult.Success)
        {
            st.Handshaken = true;
            st.Handshake21 = true;
            st.IsClient21 = true;
            st.UserId = req.AuthToken.Length > 0 ? req.AuthToken[1..] : req.AuthToken;
            st.IdentityKey = MatchIdentity.StableKeyFrom207Token(req.AuthToken);
            st.DeviceKey = MatchIdentity.DeviceKeyFrom207Token(req.AuthToken);
            st.AppId = req.AppId;
        }

        var resp = Match21Handshake.BuildHandshake21Response(result, NextServerTime());
        Send(peer, resp);
        if (Diag.LogVerbose)
            DumpCapture("match_tx_Handshake21Response", resp);
        Console.WriteLine(
            $"[match-host] TX Handshake21Response result={result} ({(byte)result}) " +
            $"len={resp.Length} hex={Convert.ToHexString(resp)}");
    }
}
