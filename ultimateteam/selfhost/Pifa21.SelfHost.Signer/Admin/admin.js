// The signer's admin page: the operator's player list (AdminApi.cs). Every change is a JSON request to this page's own
// loopback origin; nothing is cached, and a key is shown once in a dialog and never written anywhere by the page.
"use strict";

const api = "api/";
const $ = (id) => document.getElementById(id);
let state = null;

async function call(method, path, body) {
  const response = await fetch(api + path, {
    method,
    headers: body === undefined ? {} : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: "no-store",
  });
  let reply = {};
  try { reply = await response.json(); } catch { /* empty or not JSON */ }
  if (!response.ok || reply.ok === false) throw new Error(reply.error || `${response.status} ${response.statusText}`);
  return reply;
}

function toast(message, error = false) {
  const box = $("toast");
  box.textContent = message;
  box.className = error ? "toast error" : "toast";
  box.hidden = false;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => { box.hidden = true; }, error ? 7000 : 3500);
}

function when(value) {
  if (!value) return "—";
  const date = new Date(value);
  return date.toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
}

function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(props)) {
    if (key === "className") node.className = value;
    else if (key.startsWith("on")) node.addEventListener(key.slice(2), value);
    else node.setAttribute(key, value);
  }
  for (const child of children) node.append(child instanceof Node ? child : document.createTextNode(String(child)));
  return node;
}

function chip(label, value, warn = false) {
  return el("span", { className: warn ? "chip warn" : "chip" }, `${label} `, el("strong", {}, value));
}

function showKey(title, key) {
  $("key-title").textContent = title;
  $("key-value").textContent = key;
  $("key-copy").textContent = "Copy";
  $("key-dialog").showModal();
}

async function act(work, success) {
  try {
    const reply = await work();
    if (success) toast(typeof success === "function" ? success(reply) : success);
    await load();
    return reply;
  } catch (error) {
    toast(error.message, true);
    return null;
  }
}

function sessionsText(player) {
  if (!player.sessions) return "—";
  return `${player.sessions} active · last ${when(player.lastSignIn)}`;
}

function render() {
  const facts = $("facts");
  facts.replaceChildren(
    chip("Issuer", state.issuer),
    state.discord.enabled
      ? chip("Discord sign-in", state.discord.access === "any" ? "on · any account" : "on · listed players", state.discord.access === "any")
      : chip("Discord sign-in", "off"),
  );
  if (state.discord.enabled) facts.append(chip("Sessions last", `${state.discord.sessionDays} days`));

  const filter = $("filter").value.trim().toLowerCase();
  const rows = state.players.filter((p) => !filter || (p.name || "").toLowerCase().includes(filter) || p.discordId.includes(filter));
  $("count").textContent = `(${state.players.length})`;
  $("empty").hidden = state.players.length > 0;
  $("players").replaceChildren(...rows.map((player) => {
    const label = player.name || player.discordId;
    return el("tr", {},
      el("td", {}, player.name ? player.name : el("span", { className: "unnamed" }, "no name")),
      el("td", { className: "id" }, player.discordId),
      el("td", { className: "when" }, when(player.added)),
      el("td", { className: "sessions" }, sessionsText(player)),
      el("td", {}, el("div", { className: "actions" },
        el("button", { type: "button", onclick: () => rename(player) }, "Rename"),
        el("button", { type: "button", onclick: () => newKey(player, label) }, "New key"),
        el("button", { type: "button", disabled: player.sessions ? null : "", onclick: () => signOut(player, label) }, "Sign out"),
        el("button", { type: "button", className: "danger", onclick: () => remove(player, label) }, "Remove"),
      )),
    );
  }));
  for (const button of $("players").querySelectorAll("button[disabled='']")) button.disabled = true;

  $("others-card").hidden = state.others.length === 0;
  $("others").replaceChildren(...state.others.map((other) => el("tr", {},
    el("td", {}, other.name || el("span", { className: "unnamed" }, "no name")),
    el("td", { className: "id" }, other.discordId),
    el("td", { className: "sessions" }, sessionsText(other)),
    el("td", {}, el("div", { className: "actions" },
      el("button", { type: "button", onclick: () => addListed(other) }, "Add to list"),
      el("button", { type: "button", onclick: () => signOut(other, other.name || other.discordId) }, "Sign out"),
    )),
  )));
}

async function load() {
  try {
    state = await call("GET", "state");
    render();
  } catch (error) {
    toast(`Could not load the player list: ${error.message}`, true);
  }
}

async function rename(player) {
  const name = prompt(`Name for ${player.discordId} (leave empty for none):`, player.name || "");
  if (name === null) return;
  await act(() => call("POST", `players/${player.discordId}/name`, { name }), "Name saved. The club takes it from the player's next club open.");
}

async function newKey(player, label) {
  if (!confirm(`Issue a new key for ${label}? Their current key stops working immediately.`)) return;
  const reply = await act(() => call("POST", `players/${player.discordId}/key`, {}));
  if (reply) showKey(`New key for ${label}`, reply.key);
}

async function signOut(player, label) {
  if (!confirm(`Sign ${label} out of every launcher signed in with Discord?`)) return;
  await act(() => call("POST", `players/${player.discordId}/sign-out`, {}), (reply) => `${reply.ended} sign-in(s) ended.`);
}

async function remove(player, label) {
  if (!confirm(`Remove ${label}? Their key and Discord sign-ins stop working. Their club stays on the server.`)) return;
  await act(() => call("DELETE", `players/${player.discordId}`, {}), `${label} removed.`);
}

async function addListed(other) {
  await act(() => call("POST", "players", { discordId: other.discordId, name: other.name || "", withKey: false }), "Added to the list.");
}

$("add").addEventListener("submit", async (event) => {
  event.preventDefault();
  const form = event.target;
  const body = { discordId: form.discordId.value.trim(), name: form.name.value.trim(), withKey: form.withKey.checked };
  const reply = await act(() => call("POST", "players", body), body.withKey ? null : "Player added. They can sign in with Discord.");
  if (!reply) return;
  form.reset();
  form.withKey.checked = body.withKey;
  if (reply.key) showKey(`Key for ${body.name || body.discordId}`, reply.key);
});

$("key-copy").addEventListener("click", async () => {
  try {
    await navigator.clipboard.writeText($("key-value").textContent);
    $("key-copy").textContent = "Copied";
  } catch {
    // Clipboard access can be refused on plain http; the key text is selectable instead.
    getSelection().selectAllChildren($("key-value"));
    $("key-copy").textContent = "Select + Ctrl+C";
  }
});
$("key-dialog").addEventListener("close", () => { $("key-value").textContent = ""; });
$("filter").addEventListener("input", () => state && render());

load();
