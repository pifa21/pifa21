"""Discord for the Anti Grind hub: the OAuth2 authorization-code exchange (the client secret stays on the VPS), the signed-in
user's profile, and, when a bot token and server id are configured, adding the player to the Anti Grind Discord server
(scope guilds.join) and a DM for match notifications.

Secrets come only from the environment (/etc/antirevival/hub.env): DISCORD_CLIENT_SECRET, DISCORD_BOT_TOKEN. They are never
logged, returned by any API, or written anywhere else.
"""
import json
import os
import urllib.error
import urllib.parse
import urllib.request

API = "https://discord.com/api/v10"
AGENT = "AntiGrindHub (https://github.com/kevthedev10/project-lime, 1.0)"


class DiscordError(Exception):
    pass


class Discord:
    def __init__(self, client_id, client_secret, redirect_uri, bot_token=None, guild_id=None, invite=None, opener=None):
        self.client_id, self._secret, self.redirect_uri = client_id, client_secret, redirect_uri
        self._bot, self.guild_id, self.invite = bot_token, guild_id, invite
        self._open = opener or urllib.request.urlopen

    @classmethod
    def from_env(cls, env=os.environ):
        return cls(env.get("DISCORD_CLIENT_ID", "1554984399089701005"), env.get("DISCORD_CLIENT_SECRET", ""),
                   env.get("DISCORD_REDIRECT_URI", "http://127.0.0.1:47613/callback"), env.get("DISCORD_BOT_TOKEN") or None,
                   env.get("DISCORD_GUILD_ID") or None, env.get("DISCORD_INVITE") or None)

    @property
    def configured(self):
        return bool(self.client_id and self._secret)

    @property
    def scopes(self):
        return "identify guilds.join" if (self._bot and self.guild_id) else "identify"

    def public_config(self):
        return {"clientId": self.client_id, "redirectUri": self.redirect_uri, "scope": self.scopes, "invite": self.invite,
                "configured": self.configured, "authorizeUrl": "https://discord.com/oauth2/authorize"}

    def status(self):
        """For Anti Revival Tools: what is set, never the values."""
        return {"clientId": self.client_id, "redirectUri": self.redirect_uri, "clientSecret": bool(self._secret),
                "botToken": bool(self._bot), "guildId": self.guild_id, "invite": self.invite}

    def _call(self, method, path, data=None, headers=None, form=False):
        body = None
        headers = {"User-Agent": AGENT, **(headers or {})}
        if data is not None:
            if form:
                body = urllib.parse.urlencode(data).encode()
                headers["Content-Type"] = "application/x-www-form-urlencoded"
            else:
                body = json.dumps(data).encode()
                headers["Content-Type"] = "application/json"
        request = urllib.request.Request(API + path, data=body, method=method, headers=headers)
        try:
            with self._open(request, timeout=15) as response:
                text = response.read().decode("utf-8")
                return json.loads(text) if text else {}
        except urllib.error.HTTPError as error:
            detail = error.read().decode("utf-8", "replace")[:300]
            raise DiscordError(f"Discord answered {error.code} to {path.split('?')[0]}: {detail}") from None
        except (urllib.error.URLError, TimeoutError) as error:
            raise DiscordError(f"Discord could not be reached: {error}") from None

    def exchange(self, code, redirect_uri=None, code_verifier=None):
        """The authorization code from the launcher's browser sign-in -> the user's access token."""
        if not self.configured:
            raise DiscordError("Discord sign-in is not set up on the server yet (Anti Revival Tools > Discord).")
        data = {"grant_type": "authorization_code", "code": code, "redirect_uri": redirect_uri or self.redirect_uri,
                "client_id": self.client_id, "client_secret": self._secret}
        if code_verifier:
            data["code_verifier"] = code_verifier
        return self._call("POST", "/oauth2/token", data, form=True)

    def me(self, access_token):
        user = self._call("GET", "/users/@me", headers={"Authorization": f"Bearer {access_token}"})
        return {"id": str(user["id"]), "username": user.get("username") or "", "global_name": user.get("global_name"),
                "avatar": user.get("avatar")}

    def join_guild(self, user_id, access_token):
        """Adds the player to the Anti Grind server (needs the bot in that server with Create Invite). Best effort."""
        if not (self._bot and self.guild_id):
            return False
        try:
            self._call("PUT", f"/guilds/{self.guild_id}/members/{user_id}", {"access_token": access_token},
                       headers={"Authorization": f"Bot {self._bot}"})
            return True
        except DiscordError:
            return False

    def dm(self, user_id, text):
        """A direct message from the bot (match due, forfeits). Best effort: a player may block DMs."""
        if not self._bot:
            return False
        try:
            channel = self._call("POST", "/users/@me/channels", {"recipient_id": str(user_id)},
                                 headers={"Authorization": f"Bot {self._bot}"})
            self._call("POST", f"/channels/{channel['id']}/messages", {"content": text[:1900]},
                       headers={"Authorization": f"Bot {self._bot}"})
            return True
        except (DiscordError, KeyError):
            return False


def avatar_url(user):
    if user.get("avatar"):
        ext = "gif" if str(user["avatar"]).startswith("a_") else "png"
        return f"https://cdn.discordapp.com/avatars/{user['discord_id']}/{user['avatar']}.{ext}?size=128"
    index = (int(user["discord_id"]) >> 22) % 6 if str(user.get("discord_id", "")).isdigit() else 0
    return f"https://cdn.discordapp.com/embed/avatars/{index}.png"
