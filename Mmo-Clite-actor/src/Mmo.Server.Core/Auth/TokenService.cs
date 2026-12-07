using System;
using System.Security.Cryptography;
using System.Text;
using Mmo.Shared.Common;
using Mmo.Shared.Contracts;

namespace Mmo.Server.Core.Auth;

/// <summary>
/// Token 服务：HMAC 签名，**网关可自行验签，不查库**。
/// <para>格式：<c>{accountId}.{expireUnix}.{signHex}</c></para>
/// </summary>
public sealed class TokenService
{
    private readonly byte[] _secret;
    private readonly int _ttlSeconds;

    public TokenService(string secret, int ttlSeconds = 2 * 3600)
    {
        _secret = Encoding.UTF8.GetBytes(secret);
        _ttlSeconds = ttlSeconds;
    }

    public string Issue(long accountId)
    {
        long expire = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _ttlSeconds;
        string payload = $"{accountId}.{expire}";
        return payload + "." + Sign(payload);
    }

    public bool TryVerify(string token, out long accountId, out string error)
    {
        accountId = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(token))
        {
            error = "empty token";
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 3)
        {
            error = "malformed token";
            return false;
        }

        if (!long.TryParse(parts[0], out accountId) ||
            !long.TryParse(parts[1], out long expire))
        {
            error = "malformed token";
            return false;
        }

        string expect = Sign($"{accountId}.{expire}");
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expect), Encoding.ASCII.GetBytes(parts[2])))
        {
            error = "bad signature";
            return false;
        }

        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > expire)
        {
            error = "token expired";
            return false;
        }

        return true;
    }

    private string Sign(string payload)
    {
        using var hmac = new HMACSHA256(_secret);
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>账号鉴权服务。</summary>
public sealed class AuthService : IAuthService
{
    private readonly TokenService _tokens;

    /// <summary>开发模式：允许 <c>dev:{accountId}</c> 直接登录，方便 Bot/压测。</summary>
    public bool AllowDevToken = true;

    public AuthService(TokenService tokens)
    {
        _tokens = tokens;
    }

    public AuthResult Authenticate(string token)
    {
        if (AllowDevToken && token != null && token.StartsWith("dev:", StringComparison.Ordinal))
        {
            if (long.TryParse(token.AsSpan(4), out long devAccount) && devAccount > 0)
                return new AuthResult { Code = ErrorCode.Ok, AccountId = devAccount };

            return new AuthResult { Code = ErrorCode.LoginFailed, Message = "bad dev token" };
        }

        if (!_tokens.TryVerify(token, out long accountId, out string error))
        {
            return new AuthResult
            {
                Code = error == "token expired" ? ErrorCode.TokenExpired : ErrorCode.LoginFailed,
                Message = error,
            };
        }

        return new AuthResult { Code = ErrorCode.Ok, AccountId = accountId };
    }
}
