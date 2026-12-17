using System;
using System.IO;
using System.Linq;
using SilksongCoop.Net;
using SilksongCoop.Net.Crypto;
using SilksongCoop.Util;

namespace SilksongCoop.Tests;

/// <summary>Endurecimiento del saludo y del registro: lo que llega falso, retrasado o repetido no tumba lo bueno.</summary>
public static partial class Program {
    private static void RunNetHardeningTests() {
        Run("Saludo: un Challenge falsificado se ignora y la conexión sigue", ForgedChallengeIgnored);
        Run("Saludo: un Challenge falsificado con otra versión no corta la conexión", ForgedOtherVersionIgnored);
        Run("Grandes: una de baja prioridad en espera detrás de otras no se pierde", LowPriorityLargeSurvivesWait);
        Run("Registro: el mismo error repetido no escribe su traza cada vez", LogGroupsRepeatedErrors);
    }

    private static void ForgedChallengeIgnored() {
        var pair = new Pair();
        pair.Connect();
        // Un Challenge con basura desde la dirección del servidor, antes del verdadero: antes cortaba con «código incorrecto»
        pair.Network.Inject(ForgedChallenge(NetConstants.ProtocolVersion), 2000, pair.ServerTransport.EndPoint);
        Assert(pair.Pump(() => pair.Client.IsConnected && pair.ServerListener.Connected.Count == 1, 10),
            $"no se conectó tras el Challenge falso (cortes: {string.Join(",", pair.ClientListener.Disconnects)})");
        Assert(pair.ClientListener.Disconnects.Count == 0, "el Challenge falso provocó un corte");
    }

    private static void ForgedOtherVersionIgnored() {
        var pair = new Pair();
        pair.Connect();
        // La versión va antes de la prueba de que el Challenge es del servidor: uno falso con otra versión no debe cortar
        pair.Network.Inject(ForgedChallenge((ushort) (NetConstants.ProtocolVersion + 1)), 2000, pair.ServerTransport.EndPoint);
        Assert(pair.Pump(() => pair.Client.IsConnected && pair.ServerListener.Connected.Count == 1, 10),
            $"no se conectó tras el Challenge falso (cortes: {string.Join(",", pair.ClientListener.Disconnects)})");
        Assert(pair.ClientListener.Disconnects.Count == 0, "el Challenge falso con otra versión provocó un corte");
    }

    /// <summary>Un Challenge con basura (sin una prueba válida) y la versión dada, como llegaría desde el servidor.</summary>
    private static byte[] ForgedChallenge(ushort version) {
        var forged = new byte[5 + 2 + KeyExchange.PublicKeySize + KeyExchange.RandomSize + 40];
        var magic = NetConstants.Magic;
        forged[0] = (byte) magic;
        forged[1] = (byte) (magic >> 8);
        forged[2] = (byte) (magic >> 16);
        forged[3] = (byte) (magic >> 24);
        forged[4] = (byte) DatagramType.Challenge;
        forged[5] = (byte) version;
        forged[6] = (byte) (version >> 8);
        for (var i = 7; i < forged.Length; i++) {
            forged[i] = (byte) (i * 31 + 5);
        }

        return forged;
    }

    private static void LogGroupsRepeatedErrors() {
        var dir = Path.Combine(AppContext.BaseDirectory, "log-test-" + Guid.NewGuid().ToString("N"));
        try {
            Log.Init(dir, null);
            for (var i = 0; i < 200; i++) {
                Log.Error("Fallo repetido de prueba", new InvalidOperationException("mismo error"));
            }

            Log.Error("Otro error distinto", new InvalidOperationException("otro"));
            var path = Log.FilePath;
            Log.Close();
            var text = File.ReadAllText(path);
            var repeated = text.Split(new[] { "Fallo repetido de prueba" }, StringSplitOptions.None).Length - 1;
            Assert(repeated == 3, $"el error repetido salió {repeated} veces (se esperaban 3 completas)");
            Assert(text.Contains("Otro error distinto"), "un error distinto no se escribió");
        } finally {
            Log.Close();
            if (Directory.Exists(dir)) {
                Directory.Delete(dir, true);
            }
        }
    }

    private static void LowPriorityLargeSurvivesWait() {
        var timeout = NetConnection.LargeIncomingTimeout;
        // Plazo corto para no esperar 30 s: la de baja prioridad queda parada más que eso detrás de las otras
        NetConnection.LargeIncomingTimeout = 1;
        try {
            var pair = new Pair();
            pair.ConnectOrFail();
            pair.Network.Bandwidth = 400 * 1024;
            var client = pair.Client.Connection;
            var skin = new byte[1024 * 1024];
            new Random(3).NextBytes(skin);
            client.SendLarge(4, skin, skin.Length, true);
            pair.Pump(() => false, 0.3);
            for (var i = 0; i < 3; i++) {
                var other = new byte[600 * 1024];
                new Random(10 + i).NextBytes(other);
                client.SendLarge(4, other, other.Length);
            }

            Assert(pair.Pump(() => pair.ServerListener.Large.Count == 4, 30),
                $"llegaron {pair.ServerListener.Large.Count} de 4 (la de baja prioridad se perdió en la espera)");
            Assert(pair.ServerListener.Large.Any(d => d.SequenceEqual(skin)), "la de baja prioridad llegó mal");
        } finally {
            NetConnection.LargeIncomingTimeout = timeout;
        }
    }
}
