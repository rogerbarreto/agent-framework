# Agent Framework + OpenAI / Microsoft Foundry GPT-Live (WebRTC + Sideband)

This sample connects a browser to **GPT-Live (`gpt-live-1.2`)** over WebRTC (microphone audio + toggleable H.264 camera video) while attaching a server-side **sideband WebSocket** (`/live/sessions/{session_id}/attach`) driven by `LiveAgentDelegationBridge` and an Agent Framework `AIAgent` with local `AIFunction` tools (`LookupOrderStatus` and `GetCurrentUtcTime`).

## Run against Microsoft Foundry (Entra ID)

```powershell
$env:OPENAI_LIVE_ENDPOINT = "https://<your-foundry-resource>.openai.azure.com/openai/v1"
$env:OPENAI_LIVE_DEPLOYMENT = "gpt-live-1.2"
$env:OPENAI_DELEGATION_DEPLOYMENT = "gpt-6-luna"
dotnet run --tl:off
```

## Run against direct OpenAI API

```powershell
$env:OPENAI_API_KEY = "sk-..."
$env:OPENAI_LIVE_ENDPOINT = "https://api.openai.com/v1"
$env:OPENAI_LIVE_DEPLOYMENT = "gpt-live-1.2"
$env:OPENAI_DELEGATION_DEPLOYMENT = "gpt-6-luna"
dotnet run --tl:off
```

Open the printed `http://localhost:...` URL in your browser, click **Start Live Session**, and ask things like:
- "Can you check the status of order 42?" (delegates via sideband to `AIAgent` -> executes `LookupOrderStatus("42")` -> speaks the result aloud)
- Click **Share Camera (H.264)** and ask what you are holding up to the camera.
