# Direct ChatGPT Subscription Setup

Nothing connects **directly** to your own ChatGPT subscription using standard **OAuth 2.0 PKCE (`S256`)** — no third-party routers, no middleware proxies, and no API key billing required for supported subscription accounts.

## How to Connect

1. Open **Nothing** → **Settings** → **Computer Use** → **General**.
2. Select **Cloud · ChatGPT**.
3. Click **Connect ChatGPT**.
   - Nothing opens `https://auth.openai.com/oauth/authorize` in your default browser and starts a temporary loopback callback listener on `http://localhost:1455/auth/callback/`.
4. Sign in with your ChatGPT account and return to Nothing.
5. Choose your **Cloud model** (click **Refresh** to load the models available on your account) and set your **Default thinking** level (`Off`, `Low`, `Medium`, `High`, `XHigh`).
6. Click **Test** to verify the connection, then **Save**.

### Optional: Import Existing Codex CLI Session

If you already signed in locally using the OpenAI Codex CLI (`~/.codex/auth.json`), click **Import Codex CLI login** to reuse that session explicitly. Nothing never reads `~/.codex/auth.json` unless you click the button.

## Security & Token Storage

- **No plaintext tokens:** Access and refresh tokens are encrypted using **Windows DPAPI** (`DataProtectionScope.CurrentUser`) and saved only inside `Data\chatgpt-auth.json`.
- **Git-ignored by default:** `Data/` and `chatgpt-auth.json` are excluded in `.gitignore`.
- **Automatic refresh:** Access tokens refresh automatically before expiry, and retry once cleanly on HTTP `401`.
- **One-click disconnect:** Click **Sign out** at any time to wipe the encrypted token file from disk.

## Model & Thinking Level Selection

- Available models are fetched **live directly from your ChatGPT account** via `https://chatgpt.com/backend-api/codex/models?client_version=0.177.0`, strictly filtered to listed & supported models (`visibility == "list"` and `supported_in_api != false`) and sorted by priority.
- Only models actually supported by your ChatGPT account appear in the dropdown (if the catalog endpoint is unreachable offline, Nothing falls back to current Codex slugs: `gpt-6.2-sol`, `gpt-6.3-astra`, `gpt-6.1-terra`, `gpt-6-luna`).
- **Default thinking** dynamically adapts to the reasoning levels supported by the model you pick (`Off` for fastest interactive Computer Use, `Low`–`XHigh` for deeper planning).
- Click **Cancel sign-in** at any time while waiting for the browser OAuth callback to cancel immediately and free port `1455`.

## Offline Fallback

If you sign out or lose internet connectivity, **Cloud · ChatGPT** automatically falls back to your best available local on-device model (or you can switch explicitly to **Local · On-device**).

## Troubleshooting

- **"Could not start local login callback on port 1455":** Close any other running Codex/ChatGPT login browser flow using port `1455`, then click **Connect ChatGPT** again.
- **Sign-in timed out:** The browser callback waits up to 3 minutes. Click **Connect ChatGPT** to start a fresh PKCE challenge.
- **Want to use an API key instead?** Open **Settings → AI Models & Providers** to configure OpenAI API, Anthropic Claude, Google Gemini, OpenRouter, Ollama, or any OpenAI-compatible endpoint.
