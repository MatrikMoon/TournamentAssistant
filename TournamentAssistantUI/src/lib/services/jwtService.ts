import jwt_decode from "jwt-decode";

function getClaims(token: string): Record<string, any> {
  try {
    return jwt_decode<Record<string, any>>(token);
  } catch {
    return {};
  }
}

export function getAvatarFromToken(token: string) {
  const claims = getClaims(token);
  if (claims.avatarUrl) return claims.avatarUrl;

  const userId = claims["ta:discord_id"] ?? claims.discordId;
  const avatar = claims["ta:discord_avatar"] ?? claims.avatar;
  if (!avatar) return undefined;
  if (avatar.startsWith("https://")) return avatar;
  return userId
    ? `https://cdn.discordapp.com/avatars/${userId}/${avatar}.png`
    : undefined;
}

export function getUsernameFromToken(token: string) {
  const claims = getClaims(token);
  return claims["ta:discord_name"] ?? claims.global_name ?? claims.username;
}

export function getUserIdFromToken(token: string) {
  const claims = getClaims(token);
  return claims["ta:discord_id"] ?? claims.discordId;
}
