using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RSMatrix.Models;

namespace RSMatrix.Crypto;

/// <summary>
/// The cryptography of one side of an emoji verification (<c>m.sas.v1</c> with <c>curve25519-hkdf-sha256</c>, <c>sha256</c>
/// and <c>hkdf-hmac-sha256.v2</c>): an ephemeral key, the shared secret, the emojis and the MACs.
/// </summary>
internal sealed class SasKeyAgreement
{
    public const string KeyAgreementProtocol = "curve25519-hkdf-sha256";
    public const string Hash = "sha256";
    public const string MessageAuthenticationCode = "hkdf-hmac-sha256.v2";
    public const string EmojiMethod = "emoji";

    private readonly Curve25519KeyPair _ephemeral = Curve25519KeyPair.Generate();
    private byte[]? _sharedSecret;

    public string PublicKey => CryptoPrimitives.ToBase64(_ephemeral.PublicKey);

    /// <summary>Throws <see cref="CryptographicException"/> or <see cref="FormatException"/> for an unusable key.</summary>
    public void SetTheirKey(string theirPublicKey) => _sharedSecret = _ephemeral.Agree(CryptoPrimitives.FromBase64(theirPublicKey));

    /// <summary>The emojis, from the info string of the spec's "SAS HKDF calculation".</summary>
    public IReadOnlyList<VerificationEmoji> GetEmojis(string startingUser, string startingDevice, string startingKey,
        string acceptingUser, string acceptingDevice, string acceptingKey, string transactionId)
    {
        var info = $"MATRIX_KEY_VERIFICATION_SAS|{startingUser}|{startingDevice}|{startingKey}|" +
            $"{acceptingUser}|{acceptingDevice}|{acceptingKey}|{transactionId}";
        var bytes = CryptoPrimitives.Hkdf(SharedSecret, null, info, 6);
        ulong bits = 0;
        foreach (var b in bytes)
            bits = bits << 8 | b;
        // The first 42 of the 48 bits, in groups of 6.
        return Enumerable.Range(0, 7).Select(i => Emojis[(int)(bits >> (42 - 6 * i)) & 63]).ToList();
    }

    public string CalculateMac(string input, string info)
        => CryptoPrimitives.ToBase64(CryptoPrimitives.Hmac(CryptoPrimitives.Hkdf(SharedSecret, null, info, 32), Encoding.UTF8.GetBytes(input)));

    public bool VerifyMac(string input, string info, string? mac)
        => mac != null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(CalculateMac(input, info)), Encoding.UTF8.GetBytes(mac));

    /// <summary>The hash of the accepting side's public key and the start message, sent in <c>m.key.verification.accept</c>.</summary>
    public static string CalculateCommitment(string publicKey, JsonElement startContent)
    {
        var input = Encoding.UTF8.GetBytes(publicKey).Concat(CanonicalJson.Encode(startContent)).ToArray();
        return CryptoPrimitives.ToBase64(SHA256.HashData(input));
    }

    private byte[] SharedSecret => _sharedSecret ?? throw new InvalidOperationException("The other side's key is missing.");

    /// <summary>The spec's emoji table, in order.</summary>
    private static readonly VerificationEmoji[] Emojis =
    [
        new("🐶", "Dog"), new("🐱", "Cat"), new("🦁", "Lion"), new("🐎", "Horse"),
        new("🦄", "Unicorn"), new("🐷", "Pig"), new("🐘", "Elephant"), new("🐰", "Rabbit"),
        new("🐼", "Panda"), new("🐓", "Rooster"), new("🐧", "Penguin"), new("🐢", "Turtle"),
        new("🐟", "Fish"), new("🐙", "Octopus"), new("🦋", "Butterfly"), new("🌷", "Flower"),
        new("🌳", "Tree"), new("🌵", "Cactus"), new("🍄", "Mushroom"), new("🌏", "Globe"),
        new("🌙", "Moon"), new("☁️", "Cloud"), new("🔥", "Fire"), new("🍌", "Banana"),
        new("🍎", "Apple"), new("🍓", "Strawberry"), new("🌽", "Corn"), new("🍕", "Pizza"),
        new("🎂", "Cake"), new("❤️", "Heart"), new("😀", "Smiley"), new("🤖", "Robot"),
        new("🎩", "Hat"), new("👓", "Glasses"), new("🔧", "Spanner"), new("🎅", "Santa"),
        new("👍", "Thumbs Up"), new("☂️", "Umbrella"), new("⌛", "Hourglass"), new("⏰", "Clock"),
        new("🎁", "Gift"), new("💡", "Light Bulb"), new("📕", "Book"), new("✏️", "Pencil"),
        new("📎", "Paperclip"), new("✂️", "Scissors"), new("🔒", "Lock"), new("🔑", "Key"),
        new("🔨", "Hammer"), new("☎️", "Telephone"), new("🏁", "Flag"), new("🚂", "Train"),
        new("🚲", "Bicycle"), new("✈️", "Aeroplane"), new("🚀", "Rocket"), new("🏆", "Trophy"),
        new("⚽", "Ball"), new("🎸", "Guitar"), new("🎺", "Trumpet"), new("🔔", "Bell"),
        new("⚓", "Anchor"), new("🎧", "Headphones"), new("📁", "Folder"), new("📌", "Pin"),
    ];
}
