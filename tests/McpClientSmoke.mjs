import assert from "node:assert/strict";
import { setTimeout as sleep } from "node:timers/promises";
import { Client } from "../BrowserSearch/node_modules/@modelcontextprotocol/sdk/dist/esm/client/index.js";
import { StreamableHTTPClientTransport } from "../BrowserSearch/node_modules/@modelcontextprotocol/sdk/dist/esm/client/streamableHttp.js";

const token = process.env.LOCAL_LLM_GUI_MCP_TOKEN;
assert.ok(token, "Set LOCAL_LLM_GUI_MCP_TOKEN to the token copied from the GUI");
const endpoint = new URL("http://127.0.0.1:18765/mcp");
const authorization = { Authorization: `Bearer ${token}` };
const headers = {
    ...authorization,
    Accept: "application/json, text/event-stream",
    "Content-Type": "application/json"
};
const post = (message, overrides = {}) => fetch(endpoint, {
    method: "POST",
    headers: { ...headers, ...overrides },
    body: JSON.stringify({ jsonrpc: "2.0", ...message }),
    signal: AbortSignal.timeout(10_000)
});

const ping = { id: 1, method: "ping" };
assert.equal((await post(ping, { Authorization: "" })).status, 401);
assert.equal((await post(ping, { Authorization: "Bearer invalid-token" })).status, 401);
assert.equal((await post(ping, { Authorization: `bearer ${token}` })).status, 200);
assert.equal((await post(ping, { Origin: "https://example.invalid" })).status, 403);
assert.equal((await post(ping, { Origin: "null" })).status, 403);
assert.equal((await post(ping, { Origin: endpoint.origin })).status, 200);
assert.equal((await post(ping, { "MCP-Protocol-Version": "1900-01-01" })).status, 400);
assert.equal((await post({ method: "notifications/initialized" })).status, 202);
const previousVersion = await post({ id: 2, method: "initialize",
    params: { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "probe", version: "1" } } });
assert.equal((await previousVersion.json()).result.protocolVersion, "2025-06-18");
const unknown = await post({ id: 3, method: "tools/call", params: { name: "unknown_tool" } });
assert.equal((await unknown.json()).error.code, -32602);
assert.equal((await fetch(endpoint, {
    headers: { ...authorization, Accept: "text/event-stream" },
    signal: AbortSignal.timeout(10_000)
})).status, 405);

const client = new Client({ name: "local-llm-gui-smoke", version: "1.0.0" });
const transport = new StreamableHTTPClientTransport(endpoint, { requestInit: { headers: authorization } });
const call = (name, args) => client.callTool({ name, arguments: args });
async function read(name, args) {
    const result = await call(name, args);
    assert.ok(!result.isError, result.content[0]?.text);
    return JSON.parse(result.content[0].text);
}
async function waitForTurn(turnId) {
    for (let attempt = 0; attempt < 50; attempt++) {
        const result = await read("chat_result", { turnId });
        if (["completed", "cancelled", "failed"].includes(result.status)) return result;
        await sleep(200);
    }
    assert.fail("The fixture chat did not reach a terminal state");
}

async function waitForServer(connected, managed) {
    let status;
    for (let attempt = 0; attempt < 90; attempt++) {
        status = await read("server_status");
        if (status.connected === connected && status.managed === managed && !status.starting) return;
        await sleep(500);
    }
    assert.fail(`The fixture inference server did not reach the expected state: ${JSON.stringify(status)}`);
}

try {
    await client.connect(transport);
    assert.equal(client.getServerVersion().name, "local-llm-gui");
    await client.ping();
    const { tools } = await client.listTools();
    for (const name of ["app_status", "server_status", "server_start", "server_stop", "settings_get", "settings_update",
        "chat_list", "chat_new", "chat_select", "chat_history", "chat_send", "chat_result", "chat_cancel",
        "list_directory", "search_files", "read_file", "web_search", "web_read"]) {
        assert.ok(tools.some(tool => tool.name === name), `Missing tool ${name}`);
    }
    assert.ok(!tools.some(tool => ["execute_command", "write_file", "browser"].includes(tool.name)));
    assert.equal(typeof (await read("app_status")).chatBusy, "boolean");
    assert.equal(typeof (await read("server_status")).connected, "boolean");
    assert.equal(typeof (await read("settings_get")).webEnabled, "boolean");
    assert.ok(Array.isArray((await read("chat_list")).chats));
    assert.ok((await call("settings_update", { guiCommandsEnabled: true })).isError);
    assert.ok((await call("chat_send", { chatId: "invalid", text: false })).isError);
    assert.ok((await call("chat_result", { turnId: "invalid" })).isError);
    console.log("Streamable HTTP, Origin, bearer auth, discovery and read operations passed");

    // These operations mutate app state. Enable only with an isolated test data directory and mock provider.
    const fixtureChatId = process.env.LOCAL_LLM_GUI_MCP_FIXTURE_CHAT_ID;
    if (fixtureChatId) {
        const original = await read("settings_get");
        assert.equal((await read("settings_update", { showReasoning: !original.showReasoning })).showReasoning,
            !original.showReasoning);
        assert.equal((await read("settings_update", { showReasoning: original.showReasoning })).showReasoning,
            original.showReasoning);
        assert.equal((await read("chat_select", { chatId: fixtureChatId })).chatId, fixtureChatId);
        const listing = await call("list_directory", { chatId: fixtureChatId, path: "." });
        assert.ok(!listing.isError);
        assert.match(listing.content[0].text, /fixture\.txt/);
        const file = await call("read_file", { chatId: fixtureChatId, path: "fixture.txt" });
        assert.ok(!file.isError);
        assert.match(file.content[0].text, /MCP fixture/);
        assert.ok((await call("read_file", { chatId: fixtureChatId, path: "../outside.txt" })).isError);
        assert.ok((await call("web_search", { query: "test" })).isError);
        if (process.env.LOCAL_LLM_GUI_MCP_FIXTURE_SERVER === "1") {
            await waitForServer(false, false);
            try {
                await read("server_start");
                await waitForServer(true, true);
            } finally {
                await read("server_stop");
            }
            await waitForServer(false, false);
            console.log("GUI-managed fixture inference server start and stop passed");
        } else {
            assert.ok((await call("server_start")).isError);
            assert.equal((await read("server_stop")).managed, false);
        }

        const { chatId } = await read("chat_new");
        assert.equal((await read("app_status")).chatId, chatId);
        const { turnId } = await read("chat_send", { chatId, text: "MCP fixture message" });
        const answer = await waitForTurn(turnId);
        assert.equal(answer.status, "completed");
        assert.equal(answer.answer, "MCP fixture answer");
        const history = await read("chat_history", { chatId });
        assert.deepEqual(history.messages.map(message => message.text), ["MCP fixture message", "MCP fixture answer"]);

        const slow = await read("chat_send", { chatId, text: "MCP slow fixture message" });
        assert.ok((await call("chat_send", { chatId, text: "parallel message" })).isError);
        assert.ok((await call("chat_select", { chatId: fixtureChatId })).isError);
        await read("chat_cancel", { turnId: slow.turnId });
        assert.equal((await waitForTurn(slow.turnId)).status, "cancelled");
        console.log("GUI chat, settings, workspace boundaries, cancellation and idle server behavior passed");

        let throttled = false;
        for (let index = 0; index < 125; index++) {
            const response = await post({ id: 1000 + index, method: "tools/call", params: { name: "app_status" } });
            await response.text();
            if (response.status === 429) {
                assert.ok(response.headers.has("Retry-After"));
                throttled = true;
                break;
            }
            assert.equal(response.status, 200);
        }
        assert.ok(throttled, "More than 120 tool calls were accepted in one window");
        console.log("Tool call rate limit passed");
    }
} finally {
    await client.close();
}
