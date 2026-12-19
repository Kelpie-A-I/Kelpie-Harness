// Only this trusted adapter runs in Node. Pi evaluates model code inside QuickJS/WASM.
import { CodemodeSandbox } from "@earendil-works/pi-codemode";
import { parseCodemodeSource } from "@earendil-works/pi-codemode/source";
import { createInterface } from "node:readline";

const lines = createInterface({ input: process.stdin });
const send = value => process.stdout.write(JSON.stringify(value) + "\n");
const pending = new Map();
let started = false, sequence = 0;
function invoke(name, args = {}) {
    if (++sequence > 128) throw new Error("Nested tool limit exceeded.");
    const id = sequence;
    return new Promise((resolve, reject) => {
        pending.set(id, { resolve, reject });
        send({ id, name, args });
    });
}
async function run({ source, catalog, store, models }) {
    const { code, options } = parseCodemodeSource(source);
    const timeoutMs = Math.min(options.timeoutMs ?? 60000, 120000);
    const limit = Math.min(options.maxOutputTokens ?? 10000, 65536) * 4;
    const tools = catalog.map(({ name, description }) => ({
        name, description, execute: args => invoke(name, args)
    }));
    const helper = (name, execute) => ({ name, spread: true, execute: args => execute(...args) });
    const globals = [
        helper("searchTools", (query, opts = {}) => {
            const words = String(query).toLowerCase().split(/\s+/);
            return catalog.filter(t => !opts.namespace || t.name.startsWith(opts.namespace + "__"))
                .map(t => [t, words.reduce((n,w) => n + (t.name.toLowerCase().includes(w) ? 3 :
                    t.description.toLowerCase().includes(w) ? 1 : 0), 0)])
                .filter(([, score]) => score).sort((a,b) => b[1]-a[1])
                .slice(0, opts.limit ?? 8).map(([t]) => t);
        }),
        helper("describeTool", name => catalog.find(t => t.name === name)),
        helper("describeNamespace", name => {
            const tools = catalog.filter(t => t.name.startsWith(name + "__"));
            return tools.length ? { name, tools } : undefined;
        }),
        ...["getModelsOfType", "getAvailableOfType"].map(key =>
            helper("models." + key, (type, provider) => models.filter(m =>
                m.type === type && (!provider || m.provider === provider)))),
        helper("models.getModelOfType", (type, provider, id) =>
            models.find(m => m.type === type && m.provider === provider && m.id === id)),
        helper("models.classify", (model, context) => invoke("classify", { model, context })),
        helper("models.generateImages", (model, context) => invoke("generateImages", { model, context }))
    ];
    const sandbox = new CodemodeSandbox({ tools, globals, timeoutMs, memoryLimitBytes: 64 * 1024 * 1024 });
    try {
        const result = await sandbox.execute(code, { store });
        const items = result.output.filter(item => !item.console);
        if (result.ok && result.value !== undefined)
            items.push({type:"text", text:typeof result.value === "string" ? result.value : JSON.stringify(result.value)});
        const logs = result.output.filter(item => item.console).map(item => item.text);
        if (logs.length) items.push({type:"text",text:"<console_output>\n"+logs.join("\n")+"\n</console_output>"});
        const output = items.map(item => item.type === "text" ? item.text : JSON.stringify(item)).join("\n");
        send({ ok: result.ok, output, limit, error: result.error?.message, writes: result.storeWrites });
    } finally { await sandbox.close(); }
}
lines.on("line", line => {
    const message = JSON.parse(line);
    if (!started) {
        started = true;
        run(message).catch(e => send({ok:false, output:"", error:e.message})).finally(() => lines.close());
        return;
    }
    const waiter = pending.get(message.id);
    if (waiter) {
        pending.delete(message.id);
        if (message.ok) waiter.resolve(message.value);
        else waiter.reject(new Error(message.value));
    }
});
