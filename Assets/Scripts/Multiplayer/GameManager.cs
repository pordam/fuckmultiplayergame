using System;
using Unity.Netcode;
using UnityEngine;

public enum GameState { Lobby, Playing }

/// <summary>
/// Owns game phase state (Lobby/Playing) for all clients via NetworkVariable.
/// </summary>
public class GameManager : NetworkBehaviour
{
    public static GameManager Instance { get; private set; }

    // C# event — safe to subscribe before the network starts (LobbyController, FPSController).
    public static event Action OnGameStarted;

    /// <summary>Fired on all machines when the match ends and everyone returns
    /// to the lobby (MatchManager triggers it after the winner banner).
    /// Subscribers: lobby UI re-show, cursor unlock, etc.</summary>
    public static event Action OnGameReturned;

    public NetworkVariable<GameState> CurrentState = new NetworkVariable<GameState>(
        GameState.Lobby,
        NetworkVariableReadPermission.Everyone,
        NetworkVariableWritePermission.Server);

    private void Awake() => Instance = this;

    public override void OnNetworkSpawn()
    {
        CurrentState.OnValueChanged += (_, next) =>
        {
            if (next == GameState.Playing) OnGameStarted?.Invoke();
            else if (next == GameState.Lobby) OnGameReturned?.Invoke();
        };

        // Already Playing when this spawns (shouldn't happen, but guard anyway).
        if (CurrentState.Value == GameState.Playing) OnGameStarted?.Invoke();
    }

    [Rpc(SendTo.Server)]
    public void StartGameRpc()
    {
        if (!IsServer) return;
        CurrentState.Value = GameState.Playing;
    }

    /// <summary>SERVER: end the match — flips everyone back to Lobby phase.
    /// Called by MatchManager after the winner banner has been visible.</summary>
    public void ServerReturnToLobby()
    {
        if (!IsServer) return;
        CurrentState.Value = GameState.Lobby;
    }
}
