using System;
using System.IO;
using System.Security.Cryptography;

namespace TournamentAssistantServer.Utilities
{
    internal static class RSAUtilities
    {
        // .NET Core 3.1 has no RSA.ImportFromPem, so the PEM is unwrapped and base64-decoded by hand, then
        // imported with the method that matches its header. These accept both the SPKI/PKCS#8 "PUBLIC KEY" /
        // "PRIVATE KEY" forms and the PKCS#1 "RSA PUBLIC KEY" / "RSA PRIVATE KEY" forms.

        public static RSA CreateRsaFromPublicKeyPem(string pemFilePath)
        {
            return RsaFromPublicPem(File.ReadAllText(pemFilePath));
        }

        public static RSA RsaFromPublicPem(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem)) throw new ArgumentException("Empty public key PEM");

            var rsa = RSA.Create();
            if (pem.Contains("BEGIN RSA PUBLIC KEY"))
            {
                rsa.ImportRSAPublicKey(Unwrap(pem, "RSA PUBLIC KEY"), out _);
            }
            else
            {
                rsa.ImportSubjectPublicKeyInfo(Unwrap(pem, "PUBLIC KEY"), out _);
            }
            return rsa;
        }

        public static RSA RsaFromPrivatePem(string pem)
        {
            if (string.IsNullOrWhiteSpace(pem)) throw new ArgumentException("Empty private key PEM");

            var rsa = RSA.Create();
            if (pem.Contains("BEGIN RSA PRIVATE KEY"))
            {
                rsa.ImportRSAPrivateKey(Unwrap(pem, "RSA PRIVATE KEY"), out _);
            }
            else
            {
                rsa.ImportPkcs8PrivateKey(Unwrap(pem, "PRIVATE KEY"), out _);
            }
            return rsa;
        }

        // Exports the private key as an unencrypted PKCS#8 "PRIVATE KEY" PEM, the form RsaFromPrivatePem reads back
        public static string ExportPrivatePem(RSA rsa)
        {
            var der = rsa.ExportPkcs8PrivateKey();
            return Wrap("PRIVATE KEY", der);
        }

        public static RSA GenerateRsa(int keySizeBits = 3072)
        {
            return RSA.Create(keySizeBits);
        }

        private static byte[] Unwrap(string pem, string label)
        {
            var body = pem
                .Replace($"-----BEGIN {label}-----", "")
                .Replace($"-----END {label}-----", "")
                .Replace("\\n", "")
                .Replace("\r", "")
                .Replace("\n", "")
                .Trim();
            return Convert.FromBase64String(body);
        }

        private static string Wrap(string label, byte[] der)
        {
            var base64 = Convert.ToBase64String(der);
            var builder = new System.Text.StringBuilder();
            builder.Append($"-----BEGIN {label}-----\n");
            for (var i = 0; i < base64.Length; i += 64)
            {
                builder.Append(base64, i, Math.Min(64, base64.Length - i));
                builder.Append('\n');
            }
            builder.Append($"-----END {label}-----\n");
            return builder.ToString();
        }
    }
}
