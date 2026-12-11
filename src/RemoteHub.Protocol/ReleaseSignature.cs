using System;
using System.Security.Cryptography;
using System.Text;

namespace RemoteHub.Protocol
{
    /// <summary>
    /// Agent update signatures: RSA PKCS#1 v1.5 SHA-256 over UTF-8 "&lt;version&gt;|&lt;sha256 hex lower-case&gt;".
    /// Binding the version stops a signed package from being offered under another (higher) version label.
    /// Signed by tools\sign-package.ps1; verified by the server on upload and by the agent before installing.
    /// </summary>
    public static class ReleaseSignature
    {
        /// <summary>Dev key (3072-bit). Private half: secrets\update-signing-key.xml. Replace both before production.</summary>
        public const string PublicKeyXml =
            "<RSAKeyValue><Modulus>vHMnfAvCCgja54fd3bVDSnSdGd7NcrDOTnQhhfPW9OG7eAyQf3ZKT7A0mgeTjGF5A3Am972Nyc4+IA//V/Yk9LmCshBp96fTX58VzlBMk2psXgPovvY2qj0aTOX1oXeDgLHbFGDId2AMz7sb+Rq8QfRzpjGwiYie3jCBf1TnxGRc882IeljhDuOs10HwzkOxU0zk7alAn++TfRM7YJxgxHIvnB6CL1S/i2s9fxU2/EV53DiR4BxuJeWFlavKBvU/zuOSLq61Jq7jZSfuVopVPfCMABF/51kQzxOJt27cZb7ryYWRxuZLZCAxJYATN+QXYxki31gEwO1qcEVg7EKO0BMOsMacfYIGdbxQ8KT+Mf5iSOA8SEIJltinA4KzlgBk5nTkNbpjsAEY+0nAwYoZGwWXW9iT9n4JlaO8l6a8xrGvMycSkD9u5k55SuK88cyF43dEb+WWSZGMqb0LsiyIfv/8HINIPaqucEZxs7GDvAROCP+CykrSIK3hvvAI5aLp</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>";

        public static byte[] Payload(string version, string sha256Hex)
        {
            return Encoding.UTF8.GetBytes((version ?? "").Trim() + "|" + (sha256Hex ?? "").Trim().ToLowerInvariant());
        }

        /// <summary>Never throws for bad input.</summary>
        public static bool Verify(string version, string sha256Hex, string signatureB64, string publicKeyXml)
        {
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(sha256Hex) || string.IsNullOrEmpty(signatureB64)) return false;
            byte[] sig;
            try { sig = Convert.FromBase64String(signatureB64.Trim()); }
            catch (FormatException) { return false; }
            try
            {
                using (var rsa = RSA.Create())
                {
                    rsa.FromXmlString(publicKeyXml);
                    return rsa.VerifyData(Payload(version, sha256Hex), sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                }
            }
            catch (CryptographicException) { return false; }
        }
    }
}
