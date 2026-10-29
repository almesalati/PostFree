# Assistant

PostFree can use a language model you choose to write tests and scripts, explain responses and errors, create requests from a description, and answer questions. The assistant is **off until you set it up**. Nothing is sent anywhere until you pick a provider and a model and then ask for something.

Open it from **Tools > Assistant** (it opens as a tab), or from the response pane's **More actions > Explain with the assistant**. The conversation is kept while the app runs, also when you close the tab or switch workspaces.

## Setting it up

Click the settings button in the assistant window:

1. Pick a **preset**: OpenAI, Anthropic, Ollama (local), LM Studio (local) or OpenRouter. A preset fills in the API style and base URL.
2. **API style**: *OpenAICompatible* works with any server that offers the OpenAI chat completions API, including Ollama, LM Studio, OpenRouter and most gateways. *Anthropic* uses the Anthropic Messages API.
3. **Base URL**: leave it empty to use the provider's default, or point it at your own server or gateway.
4. **Model**: type a model id, or click **Load models** to choose from the ones the provider offers.
5. **API key**: not needed for local servers. The key is stored with the operating system's protection (DPAPI on Windows, the Keychain on macOS, libsecret on Linux), never as plain text and never in the workspace.
6. Click **Save**.

With Ollama or LM Studio, everything stays on your computer.

## Actions

Each action works on the active request tab:

| Action | What it does |
|---|---|
| **Write tests** | Writes a post-response test script from the request's last response. **Add as post-response step** puts it in a new script step named *Assistant*. |
| **Explain response** | Explains the response, or, for an error or a 4xx/5xx status, what probably went wrong and how to fix it. |
| **Pre-request script** | Writes a pre-request script that does what you typed in the message box, for example "sign the body with HMAC-SHA256 using the secret variable and set X-Signature". **Add as pre-request step** adds it. |
| **New request** | Turns the description in the message box into a request. **Create request** adds it where new requests go. |

Generated scripts are added as separate steps, so you can review, disable or delete them on the request's **Scripts** tab.

## Chat

Type in the message box and press **Send** (Ctrl+Enter). With **Include the active request and its response** checked, the conversation includes the active request and its last response, redacted as described below. **Stop** cancels a reply; **Clear** starts over.

## What is sent, and what isn't

Only what an action or message needs is sent, and only to the provider you configured:

- The request is sent as you wrote it. `{{variables}}` are never resolved, so values from environments and secrets stay on your computer.
- Values of headers, query parameters and form fields whose names suggest a secret are replaced with `<redacted>`. The same goes for auth passwords, tokens and keys, cookies, `Bearer` and `Basic` credentials, and URL passwords. Names containing `key`, `token`, `secret`, `auth`, `session`, `password`, `cookie`, `credential` or `signature` count as secret.
- Request and response bodies are redacted the same way and cut to 16 KB. Binary responses are described, not sent.
- Request scripts are never sent, because they can hold literal secrets.

Redaction errs on the side of hiding too much. Values inside arrays, XML or URL paths may not be caught, so don't use the assistant on requests whose bodies hold secrets you can't share with the provider.

## Without a model: built-in smart actions

Some help needs no model and works offline:

- **Generate tests from this response** (response pane, **More actions**) adds a post-response step that checks the status, a response-time budget, the content type and the JSON body's shape.
- In the response's **Tree** view, right-click a value and choose **Save as variable…**. A post-response line then saves that value on every send, to the active environment (where it is also set right away) or to a collection variable. **Add test for this value** adds a test that checks it.
- Hints for failed sends and unexpected responses appear in the response pane and the [console](console.md).
