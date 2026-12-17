using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PluginForRevit2022.Mcp
{
    /// <summary>
    /// WebSocket-сервер на localhost, к которому подключается MCP-сервер (Node.js).
    /// Схема взята из REVIT_MCP_study (MIT): HttpListener + одно эксклюзивное подключение.
    ///  - Рукопожатие с заголовком Origin отклоняется (403): так страница в браузере
    ///    не сможет управлять Revit. MCP-сервер на Node заголовок Origin не отправляет.
    ///  - Одновременно работают до MaxClients подключений (несколько копий MCP-сервера: Claude Desktop,
    ///    сессии Claude Code, Codex). Команды всех клиентов идут в одну очередь Revit, ответ — своему клиенту.
    ///    Сверх лимита новые получают 409.
    /// Все методы безопасно вызывать из UI-потока Revit; диалоги здесь не показываются.
    /// </summary>
    internal sealed class McpSocketService
    {
        private readonly object _sync = new object();
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private HttpListener _listener;
        private CancellationTokenSource _cts;
        private const int MaxClients = 8;
        private readonly Dictionary<long, ClientInfo> _clients = new Dictionary<long, ClientInfo>();
        private long _generation;
        private string TokenPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AerBIM", "mcp", $"token-{Port}");

        private sealed class ClientInfo
        {
            public WebSocket Socket;
            public string Remote;
            public DateTime ConnectedAt;
        }

        public McpSocketService(int port)
        {
            Port = port;
        }

        public int Port { get; }

        public bool IsRunning { get; private set; }

        /// <summary>Пришла команда от MCP-сервера. Вызывается в фоновом потоке.</summary>
        public event Action<McpRequest, long> CommandReceived;

        /// <summary>Изменилось состояние подключения. Вызывается в фоновом потоке.</summary>
        public event Action ConnectionChanged;

        public (bool connected, string remote, DateTime? since) GetStatus()
        {
            lock (_sync)
            {
                int count = 0;
                DateTime? first = null;
                var remotes = new List<string>();
                foreach (ClientInfo client in _clients.Values)
                {
                    if (client.Socket.State != WebSocketState.Open) continue;
                    count++;
                    remotes.Add(client.Remote);
                    if (first == null || client.ConnectedAt < first) first = client.ConnectedAt;
                }
                if (count == 0) return (false, null, null);
                string text = count == 1 ? remotes[0] : $"{count} клиентов ({string.Join(", ", remotes)})";
                return (true, text, first);
            }
        }

        /// <summary>
        /// Запускает прослушивание порта. Бросает исключение с понятным текстом, если порт занят.
        /// </summary>
        public void Start()
        {
            if (IsRunning)
            {
                return;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://localhost:{Port}/");
            try
            {
                listener.Start();
            }
            catch (HttpListenerException ex)
            {
                listener.Close();
                throw new InvalidOperationException(
                    $"Не удалось занять порт {Port}: {ex.Message}. " +
                    "Возможно, его использует другая программа или другой экземпляр Revit.", ex);
            }

            string connectionToken;
            try
            {
                byte[] secret = new byte[32];
                using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(secret);
                connectionToken = Convert.ToBase64String(secret);
                Directory.CreateDirectory(Path.GetDirectoryName(TokenPath));
                File.WriteAllText(TokenPath, connectionToken, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                listener.Close();
                McpLog.Error("Не удалось создать файл токена MCP", ex);
                throw new InvalidOperationException("Не удалось создать файл токена MCP: " + ex.Message, ex);
            }

            _listener = listener;
            _cts = new CancellationTokenSource();
            IsRunning = true;
            McpLog.Info($"Сервер запущен на localhost:{Port}");

            CancellationToken token = _cts.Token;
            Task.Run(() => AcceptLoopAsync(listener, connectionToken, token));
        }

        /// <summary>Останавливает сервер и закрывает подключение.</summary>
        public void Stop()
        {
            if (!IsRunning)
            {
                return;
            }

            IsRunning = false;
            try { _cts?.Cancel(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }

            DropActiveConnection();
            try { File.Delete(TokenPath); }
            catch (Exception ex) { McpLog.Error("Не удалось удалить файл токена MCP", ex); }

            try { _listener?.Stop(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }
            try { _listener?.Close(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }
            _listener = null;

            McpLog.Info("Сервер остановлен");
            ConnectionChanged?.Invoke();
        }

        /// <summary>
        /// Сброс: разрывает текущее подключение и заново открывает порт.
        /// MCP-сервер переподключится автоматически при следующем запросе.
        /// </summary>
        public void Reset()
        {
            McpLog.Info("Сброс соединения и порта");
            Stop();
            Start();
        }

        public bool IsCurrent(long generation)
        {
            lock (_sync)
                return _clients.TryGetValue(generation, out ClientInfo client) && client.Socket.State == WebSocketState.Open;
        }

        public async Task SendAsync(long generation, McpResponse response)
        {
            WebSocket socket;
            lock (_sync)
                socket = _clients.TryGetValue(generation, out ClientInfo client) ? client.Socket : null;
            if (socket == null || socket.State != WebSocketState.Open)
            {
                McpLog.Info($"Ответ {response.RequestId} не отправлен: нет подключения");
                return;
            }

            // Ответ, который нельзя сериализовать (тип, словарь с нестроковыми ключами, размер), уходит ошибкой —
            // иначе MCP-сервер ждал бы до таймаута.
            byte[] bytes;
            try
            {
                bytes = Encoding.UTF8.GetBytes(McpJson.Serialize(response));
            }
            catch (Exception ex)
            {
                McpLog.Error($"Ответ {response.RequestId} не сериализуется", ex);
                bytes = Encoding.UTF8.GetBytes(McpJson.Serialize(McpResponse.Fail(response.RequestId,
                    $"Команда выполнена, но ответ не удалось передать: {ex.Message}")));
            }
            await _sendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                McpLog.Error($"Ошибка отправки ответа {response.RequestId}", ex);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        private async Task AcceptLoopAsync(HttpListener listener, string connectionToken, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        McpLog.Error("Ошибка приёма подключения", ex);
                    }
                    return; // слушатель остановлен
                }

                try
                {
                    await HandleContextAsync(context, connectionToken, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    McpLog.Error("Ошибка обработки подключения", ex);
                }
            }
        }

        private async Task HandleContextAsync(HttpListenerContext context, string connectionToken, CancellationToken token)
        {
            if (!context.Request.IsWebSocketRequest)
            {
                Reject(context, 400);
                return;
            }

            if (!string.IsNullOrEmpty(context.Request.Headers["Origin"]))
            {
                McpLog.Info($"Отклонено подключение с Origin '{context.Request.Headers["Origin"]}' (403)");
                Reject(context, 403);
                return;
            }

            if (!TokenEquals(connectionToken, context.Request.Headers["X-AerBIM-Token"]))
            {
                McpLog.Info("Отклонено подключение без действительного токена MCP (401)");
                Reject(context, 401);
                return;
            }

            lock (_sync)
            {
                // Сокеты, закрытые без уведомления, не занимают место.
                var dead = new List<long>();
                foreach (var pair in _clients)
                    if (pair.Value.Socket.State != WebSocketState.Open) dead.Add(pair.Key);
                foreach (long id in dead) _clients.Remove(id);

                if (_clients.Count >= MaxClients)
                {
                    McpLog.Info($"Отклонено подключение: уже {_clients.Count} клиентов (409)");
                    Reject(context, 409);
                    return;
                }
            }

            // keep-alive: оборванное без FIN подключение (сон, сеть) обнаруживается и освобождается.
            HttpListenerWebSocketContext wsContext = await context.AcceptWebSocketAsync(null, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            string remote = context.Request.RemoteEndPoint?.ToString();
            long generation;
            int clientCount;
            lock (_sync)
            {
                if (token.IsCancellationRequested)
                {
                    wsContext.WebSocket.Dispose();
                    return;
                }
                generation = ++_generation;
                _clients[generation] = new ClientInfo { Socket = wsContext.WebSocket, Remote = remote, ConnectedAt = DateTime.Now };
                clientCount = _clients.Count;
            }
            McpLog.Info($"MCP-сервер подключён: {remote} (клиентов: {clientCount})");
            ConnectionChanged?.Invoke();

            _ = Task.Run(() => ReceiveLoopAsync(wsContext.WebSocket, generation, token));
        }

        private static bool TokenEquals(string expected, string actual)
        {
            if (actual == null || actual.Length != expected.Length) return false;
            int mismatch = 0;
            for (int i = 0; i < expected.Length; i++) mismatch |= expected[i] ^ actual[i];
            return mismatch == 0;
        }

        private async Task ReceiveLoopAsync(WebSocket socket, long generation, CancellationToken token)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
                {
                    using (var message = new MemoryStream())
                    {
                        WebSocketReceiveResult result;
                        do
                        {
                            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                            if (result.MessageType == WebSocketMessageType.Close)
                            {
                                return;
                            }
                            message.Write(buffer, 0, result.Count);
                        }
                        while (!result.EndOfMessage);

                        string json = Encoding.UTF8.GetString(message.ToArray());
                        McpRequest request;
                        try
                        {
                            request = McpJson.ParseRequest(json);
                        }
                        catch (Exception ex)
                        {
                            McpLog.Error("Некорректный JSON от MCP-сервера", ex);
                            continue;
                        }

                        if (request?.CommandName == null)
                        {
                            await SendAsync(generation, McpResponse.Fail(request?.RequestId, "Не указано имя команды (CommandName)."))
                                .ConfigureAwait(false);
                            continue;
                        }

                        McpLog.Info($"Команда {request.CommandName} ({request.RequestId})");
                        CommandReceived?.Invoke(request, generation);
                    }
                }
            }
            catch (OperationCanceledException repositoryRuleException)
            {
                // остановка сервера
                PluginForRevit2022.Core.PluginLog.Info("McpSocketService.handled", repositoryRuleException.Message);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    McpLog.Error("Соединение прервано", ex);
                }
            }
            finally
            {
                bool wasActive;
                lock (_sync)
                {
                    wasActive = _clients.Remove(generation);
                }
                try { socket.Dispose(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }
                if (wasActive)
                {
                    McpLog.Info($"MCP-сервер отключён (генерация {generation})");
                    ConnectionChanged?.Invoke();
                }
            }
        }

        private void DropActiveConnection()
        {
            List<WebSocket> sockets = new List<WebSocket>();
            lock (_sync)
            {
                foreach (ClientInfo client in _clients.Values) sockets.Add(client.Socket);
                _clients.Clear();
            }
            foreach (WebSocket socket in sockets)
            {
                try { socket.Abort(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }
                try { socket.Dispose(); } catch (Exception repositoryRuleException) { /* ignore */  PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message); }
            }
        }

        private static void Reject(HttpListenerContext context, int statusCode)
        {
            try
            {
                context.Response.StatusCode = statusCode;
                context.Response.Close();
            }
            catch (Exception repositoryRuleException)
            {
                // ignore
                PluginForRevit2022.Core.PluginLog.Warn("McpSocketService.handled", repositoryRuleException.Message);
            }
        }
    }
}
