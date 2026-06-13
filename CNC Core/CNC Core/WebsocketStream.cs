/*
 * WebsocketStream.cs - part of CNC Controls library
 *
 * v0.47 / 2026-06-11 / Io Engineering (Terje Io)
 *
 * Reimplemented on the built-in System.Net.WebSockets.ClientWebSocket so the
 * external websocket-sharp dependency is no longer required (and the code runs
 * on modern .NET). Structure mirrors TelnetStream.
 *
 */

/*

Copyright (c) 2018-2026, Io Engineering (Terje Io)
All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

using System;
using System.Text;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace CNC.Core
{
#if USEWEBSOCKET
    public class WebsocketStream : StreamComms
    {
        private ClientWebSocket websocket = null;
        private CancellationTokenSource cts = null;
        private readonly byte[] buffer = new byte[512];
        private readonly object sendLock = new object();    // ClientWebSocket forbids overlapping sends
        private readonly object closeLock = new object();   // makes teardown idempotent / thread-safe
        private volatile bool _isOpen = false;
        private volatile Comms.State state = Comms.State.ACK;
        private StringBuilder input = new StringBuilder(1024);
        private Dispatcher Dispatcher { get; set; }

        public event DataReceivedHandler DataReceived;

        public WebsocketStream(string host, Dispatcher dispatcher)
        {
            Comms.com = this;
            Reply = string.Empty;
            Dispatcher = dispatcher;

            if (!(host.StartsWith("ws://") || host.StartsWith("wss://")))
                host = "ws://" + host;

            try
            {
                cts = new CancellationTokenSource();
                websocket = new ClientWebSocket();
                // Bounded connect so an unreachable host can't block the UI thread indefinitely.
                using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    websocket.ConnectAsync(new Uri(host), connectCts.Token).GetAwaiter().GetResult();
                if ((_isOpen = websocket.State == WebSocketState.Open))
                    Task.Run(ReadLoop);
            }
            catch
            {
                Cleanup(false);   // dispose the half-open socket on connect failure/timeout
            }
        }

        ~WebsocketStream()
        {
            Cleanup(false);   // never block the finalizer thread on a network round-trip
        }

        public Comms.StreamType StreamType { get { return Comms.StreamType.Websocket; } }
        public bool IsOpen { get { return websocket != null && _isOpen; } }
        public int OutCount { get { return 0; } }
        public Comms.State CommandState { get { return state; } set { state = value; } }
        public string Reply { get; private set; }
        public bool EventMode { get; set; } = true;
        public Action<int> ByteReceived { get; set; }

        public void PurgeQueue()
        {
            Reply = string.Empty;
            if (!EventMode)
                input.Clear();
        }

        public void Close()
        {
            Cleanup(true);
        }

        // Tears down the socket and cancellation source exactly once, regardless of who initiates
        // (explicit Close, server-side close detected in ReadLoop, connect failure, or finalizer).
        // graceful=true attempts the close handshake; graceful=false aborts (used off the UI/finalizer
        // thread to avoid blocking on a network round-trip).
        private void Cleanup(bool graceful)
        {
            lock (closeLock)
            {
                _isOpen = false;

                ClientWebSocket ws = websocket;
                CancellationTokenSource c = cts;
                websocket = null;
                cts = null;

                if (c != null)
                    try { c.Cancel(); } catch { }

                if (ws != null)
                {
                    try
                    {
                        if (graceful && ws.State == WebSocketState.Open)
                            ws.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None).GetAwaiter().GetResult();
                        else
                            ws.Abort();
                    }
                    catch { }
                    try { ws.Dispose(); } catch { }
                }

                if (c != null)
                    try { c.Dispose(); } catch { }
            }
        }

        public int ReadByte()
        {
            int c = input.Length == 0 ? -1 : input[0];

            if (c != -1)
                input.Remove(0, 1);

            return c;
        }

        public void WriteByte(byte data)
        {
            Send(new byte[1] { data }, 1);
        }

        public void WriteBytes(byte[] bytes, int len)
        {
            Send(bytes, len);
        }

        public void WriteString(string data)
        {
            byte[] bytes = Encoding.Default.GetBytes(data);

            Send(bytes, bytes.Length);
        }

        private void Send(byte[] bytes, int len)
        {
            ClientWebSocket ws = websocket;
            if (ws == null)
                return;

            try
            {
                // ClientWebSocket allows only one outstanding send; serialize concurrent senders
                // (status poller thread + UI thread) so real-time commands aren't dropped.
                lock (sendLock)
                    ws.SendAsync(new ArraySegment<byte>(bytes, 0, len), WebSocketMessageType.Binary, true, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }

        public void WriteCommand(string command)
        {
            state = Comms.State.AwaitAck;

            if (command.Length == 1 && command != GrblConstants.CMD_PROGRAM_DEMARCATION)
                WriteByte((byte)command.ToCharArray()[0]);
            else
            {
                command += "\r";
                WriteString(command);
            }
        }

        public void AwaitAck()
        {
            while (Comms.com.CommandState == Comms.State.DataReceived || Comms.com.CommandState == Comms.State.AwaitAck)
                EventUtils.DoEvents();
        }

        public void AwaitAck(string command)
        {
            WriteCommand(command);

            while (Comms.com.CommandState == Comms.State.DataReceived || Comms.com.CommandState == Comms.State.AwaitAck) ;
        }

        public void AwaitResponse()
        {
            while (Comms.com.CommandState == Comms.State.AwaitAck)
                EventUtils.DoEvents();
        }

        public void AwaitResponse(string command)
        {
            WriteCommand(command);

            while (Comms.com.CommandState == Comms.State.AwaitAck) ;
        }

        public string GetReply(string command)
        {
            Reply = string.Empty;
            WriteCommand(command);

            while (state == Comms.State.AwaitAck)
                EventUtils.DoEvents();

            return Reply;
        }

        private int gp()
        {
            int pos = 0; bool found = false;

            while (!found && pos < input.Length)
                found = input[pos++] == '\n';

            return found ? pos - 1 : 0;
        }

        private async Task ReadLoop()
        {
            // Snapshot the socket/token so a concurrent Cleanup() nulling the fields can't NRE here.
            ClientWebSocket ws = websocket;
            CancellationToken token = cts?.Token ?? CancellationToken.None;

            try
            {
                while (_isOpen && ws != null && ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token);

                    if (result.MessageType == WebSocketMessageType.Close)
                        break;

                    Process(buffer, result.Count);
                }
            }
            catch
            {
            }

            Cleanup(false);   // server-initiated close / error: release the socket and CTS
        }

        private void Process(byte[] buf, int bytesAvailable)
        {
            int pos = 0;

            lock (input)
            {
                input.Append(Encoding.ASCII.GetString(buf, 0, bytesAvailable));

                if (EventMode)
                {
                    while (input.Length > 0 && (pos = gp()) > 0)
                    {
                        Reply = input.ToString(0, pos - 1);
                        input.Remove(0, pos + 1);
                        state = Reply == "ok" ? Comms.State.ACK : (Reply.StartsWith("error") ? Comms.State.NAK : Comms.State.DataReceived);
                        if (Reply.Length != 0 && DataReceived != null)
                            Dispatcher.Invoke(DataReceived, Reply);
                    }
                }
                else
                    ByteReceived?.Invoke(ReadByte());
            }
        }
    }
#endif
}
