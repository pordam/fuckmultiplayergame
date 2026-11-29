using Unity.Netcode;
using Unity.Netcode.Components;

/// <summary>
/// Owner-authority NetworkTransform: the locally-simulated tutorial Rigidbody
/// player commits its own transform (standard NGO recipe for client-driven
/// physics). The server relays state to everyone else; puppets are driven.
/// </summary>
public class ClientNetworkTransform : NetworkTransform
{
    protected override bool OnIsServerAuthoritative()
    {
        return false;
    }
}