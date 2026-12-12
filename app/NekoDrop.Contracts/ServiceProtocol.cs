// SPDX-License-Identifier: GPL-2.0-only
using System.Security.Cryptography;

namespace NekoDrop.Contracts;

/// <summary>
/// Canonical constants for the NekoDropService control pipe (\\.\pipe\nekodrop)
/// and ECDSA P-256 signature verification shared across the client store and service radio plugins.
/// </summary>
public static class ServiceProtocol
{
    public const string ControlPipeName = "nekodrop";

    /// <summary>
    /// ECDSA P-256 public keys (SubjectPublicKeyInfo, base64) trusted to sign official
    /// store indexes and reviewed radio plugin manifests. One valid signature suffices.
    /// </summary>
    public static readonly string[] OfficialStorePublicKeys =
    [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAELKLEF5nUI+qxa132QWpPheErEKl4fkqoe2fqhUFYxwthDmu3IM+UP0CGRWC28ccovWd0yhnaxON3QGFP/9/Cng==",
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1UzFpMABlE+j2FHIALNuPZeaLXCZsj6r4LvBCQxCLdllUkIVLJOi3NZNyUkKP5BBgX7HwUGbtGhKFJwkqlCO8A==",
    ];

    /// <summary>
    /// Verifies that <paramref name="signatures"/> (one base64 RFC 3279 DER ECDSA-SHA256
    /// signature per line) contains a valid signature over <paramref name="data"/> from at
    /// least one of <paramref name="publicKeys"/> (defaults to <see cref="OfficialStorePublicKeys"/>).
    /// </summary>
    public static bool VerifyEcdsaP256(byte[] data, string signatures, IEnumerable<string>? publicKeys = null)
    {
        var lines = signatures.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var publicKey in publicKeys ?? OfficialStorePublicKeys)
            foreach (var line in lines.Take(8))
                try
                {
                    using var key = ECDsa.Create();
                    key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
                    if (key.VerifyData(data, Convert.FromBase64String(line), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                        return true;
                }
                catch (Exception e) when (e is FormatException or CryptographicException) { }
        return false;
    }

    public static class Commands
    {
        public const string Status = "status";
        public const string ClientOpen = "client-open";
        public const string ClientQuit = "client-quit";
        public const string Wake = "wake";
        public const string PanelVisible = "panel-visible";
        public const string Touch = "touch";
        public const string TransferDone = "transfer-done";
        public const string Stop = "stop";
        public const string Mode = "mode";
        public const string FastUnlock = "fast-unlock";
        public const string CoexPlan = "coex-plan";
        public const string PinChannel = "pin-channel";
        public const string HighThroughput = "high-throughput";
        public const string DataPlaneAccel = "data-plane-accel";
        public const string StationWifi6 = "station-wifi6";
        public const string KeepWindowsMac = "keep-windows-mac";
        public const string QuickReleaseOnDemand = "quick-release-ondemand";
        public const string IdleSeconds = "idle-seconds";
        public const string Cards = "cards";
        public const string CardManual = "card-manual";
        public const string WifiScan = "wifi-scan";
        public const string WifiConnect = "wifi-connect";
        public const string WifiDisconnect = "wifi-disconnect";
        public const string WifiForget = "wifi-forget";
        public const string WifiAuto = "wifi-auto";
    }

    public static class Events
    {
        public const string State = "state";
        public const string Log = "log";
        public const string ClientQuit = "client-quit";
        public const string Cards = "cards";
        public const string CardManual = "card-manual";
        public const string WifiConnect = "wifi-connect";
    }
}
