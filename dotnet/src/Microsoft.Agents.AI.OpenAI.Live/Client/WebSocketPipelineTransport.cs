// Copyright (c) Microsoft. All rights reserved.

using System.ClientModel.Primitives;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;

namespace Microsoft.Agents.AI.OpenAI.Live;

/// <summary>
/// A <see cref="PipelineTransport"/> that runs standard <see cref="System.ClientModel"/> policies
/// (such as <see cref="AuthenticationPolicy"/>, bearer token acquisition, and custom header policies)
/// and establishes a <see cref="ClientWebSocket"/> using the resulting request headers.
/// </summary>
internal sealed class WebSocketPipelineTransport : PipelineTransport
{
    private readonly Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>>? _connector;

    internal WebSocketPipelineTransport(
        Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>>? connector = null)
    {
        this._connector = connector;
    }

    protected override PipelineMessage CreateMessageCore()
        => new WebSocketPipelineMessage();

    protected override void ProcessCore(PipelineMessage message)
        => throw new NotSupportedException("GPT-Live WebSocket connections require asynchronous execution.");

    protected override async ValueTask ProcessCoreAsync(PipelineMessage message)
    {
        if (message is not WebSocketPipelineMessage wsMessage)
        {
            throw new InvalidOperationException($"Expected {nameof(WebSocketPipelineMessage)}.");
        }

        Uri requestUri = wsMessage.Request.Uri
            ?? throw new InvalidOperationException("The WebSocket request URI must be set.");

        // Authentication policies expect an http/https request URI during pipeline execution;
        // convert back to ws/wss immediately before opening the socket.
        UriBuilder wsUriBuilder = new(requestUri);
        if (string.Equals(requestUri.Scheme, "http", StringComparison.OrdinalIgnoreCase))
        {
            wsUriBuilder.Scheme = "ws";
        }
        else if (string.Equals(requestUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            wsUriBuilder.Scheme = "wss";
        }

        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> header in wsMessage.Request.Headers)
        {
            headers[header.Key] = header.Value;
        }

        try
        {
            if (this._connector is not null)
            {
                wsMessage.Socket = await this._connector(wsUriBuilder.Uri, headers, wsMessage.CancellationToken).ConfigureAwait(false);
            }
            else
            {
                ClientWebSocket clientWebSocket = new();
                try
                {
                    foreach (KeyValuePair<string, string> header in headers)
                    {
                        clientWebSocket.Options.SetRequestHeader(header.Key, header.Value);
                    }

                    await clientWebSocket.ConnectAsync(wsUriBuilder.Uri, wsMessage.CancellationToken).ConfigureAwait(false);
                    wsMessage.Socket = clientWebSocket;
                }
                catch
                {
                    clientWebSocket.Dispose();
                    throw;
                }
            }

            wsMessage.SetResponse(new WebSocketHandshakeResponse(101, "Switching Protocols"));
        }
        catch (WebSocketException ex)
        {
            // Capture the handshake exception so ClientPipeline finishes cleanly and LiveClient rethrows it directly.
            wsMessage.HandshakeException = ex;
            wsMessage.SetResponse(new WebSocketHandshakeResponse(502, ex.Message));
        }
    }

    internal sealed class WebSocketPipelineMessage : PipelineMessage
    {
        internal WebSocketPipelineMessage()
            : base(new WebSocketPipelineRequest())
        {
        }

        internal WebSocket? Socket { get; set; }

        internal WebSocketException? HandshakeException { get; set; }

        internal void SetResponse(PipelineResponse response)
        {
            this.Response = response;
        }

        internal WebSocket? TakeSocket()
        {
            WebSocket? socket = this.Socket;
            this.Socket = null;
            return socket;
        }

        internal void ThrowIfHandshakeFailed()
        {
            if (this.HandshakeException is not null)
            {
                ExceptionDispatchInfo.Capture(this.HandshakeException).Throw();
            }
        }
    }

    private sealed class WebSocketPipelineRequest : PipelineRequest
    {
        private readonly WebSocketRequestHeaders _headers = new();
        private string _method = "GET";
        private Uri? _uri;
        private System.ClientModel.BinaryContent? _content;

        protected override string MethodCore
        {
            get => this._method;
            set => this._method = value;
        }

        protected override Uri? UriCore
        {
            get => this._uri;
            set => this._uri = value;
        }

        protected override System.ClientModel.BinaryContent? ContentCore
        {
            get => this._content;
            set => this._content = value;
        }

        protected override PipelineRequestHeaders HeadersCore => this._headers;

        public override void Dispose()
        {
            this._content?.Dispose();
        }
    }

    private sealed class WebSocketRequestHeaders : PipelineRequestHeaders
    {
        private readonly Dictionary<string, List<string>> _values = new(StringComparer.OrdinalIgnoreCase);

        public override void Add(string name, string value)
        {
            if (!this._values.TryGetValue(name, out List<string>? list))
            {
                list = [];
                this._values[name] = list;
            }

            list.Add(value);
        }

        public override void Set(string name, string value)
        {
            this._values[name] = [value];
        }

        public override bool Remove(string name) => this._values.Remove(name);

        public override bool TryGetValue(string name, out string? value)
        {
            if (this._values.TryGetValue(name, out List<string>? list) && list.Count > 0)
            {
                value = string.Join(",", list);
                return true;
            }

            value = null;
            return false;
        }

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            if (this._values.TryGetValue(name, out List<string>? list) && list.Count > 0)
            {
                values = list;
                return true;
            }

            values = null;
            return false;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            foreach (KeyValuePair<string, List<string>> pair in this._values)
            {
                if (pair.Value.Count > 0)
                {
                    yield return new KeyValuePair<string, string>(pair.Key, string.Join(",", pair.Value));
                }
            }
        }
    }

    private sealed class WebSocketHandshakeResponse : PipelineResponse
    {
        private readonly WebSocketResponseHeaders _headers = new();
        private readonly int _status;
        private readonly string _reasonPhrase;

        internal WebSocketHandshakeResponse(int status, string reasonPhrase)
        {
            this._status = status;
            this._reasonPhrase = reasonPhrase;
        }

        public override int Status => this._status;

        public override string ReasonPhrase => this._reasonPhrase;

        protected override PipelineResponseHeaders HeadersCore => this._headers;

        public override Stream? ContentStream
        {
            get => null;
            set { }
        }

        public override BinaryData Content => BinaryData.Empty;

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => BinaryData.Empty;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => new(BinaryData.Empty);

        public override void Dispose()
        {
        }
    }

    private sealed class WebSocketResponseHeaders : PipelineResponseHeaders
    {
        public override bool TryGetValue(string name, out string? value)
        {
            value = null;
            return false;
        }

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            yield break;
        }
    }
}
