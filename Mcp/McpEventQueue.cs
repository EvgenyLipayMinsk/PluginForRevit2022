using System;
using System.Collections.Concurrent;
using Autodesk.Revit.UI;

namespace PluginForRevit2022.Mcp
{
    /// <summary>
    /// Переносит команды из фонового потока WebSocket в UI-поток Revit:
    /// Revit API можно вызывать только оттуда.
    /// Очередь FIFO: команды, пришедшие подряд, не теряются (решение из REVIT_MCP_study, MIT).
    /// Создавать только в контексте Revit API (OnStartup или команда).
    /// </summary>
    internal sealed class McpEventQueue : IExternalEventHandler
    {
        private readonly ConcurrentQueue<(McpRequest Request, Func<bool> IsCurrent, Action<UIApplication> Run)> _queue =
            new ConcurrentQueue<(McpRequest Request, Func<bool> IsCurrent, Action<UIApplication> Run)>();
        private readonly ExternalEvent _externalEvent;

        public McpEventQueue()
        {
            _externalEvent = ExternalEvent.Create(this);
        }

        public void Enqueue(McpRequest request, Func<bool> isCurrent, Action<UIApplication> action)
        {
            _queue.Enqueue((request, isCurrent, action));
            ExternalEventRequest result = _externalEvent.Raise();
            if (result != ExternalEventRequest.Accepted && result != ExternalEventRequest.Pending)
            {
                McpLog.Info($"ExternalEvent.Raise вернул {result}; команда выполнится при следующем вызове");
            }
        }

        public void Execute(UIApplication app)
        {
            while (_queue.TryDequeue(out var command))
            {
                if (!command.IsCurrent())
                {
                    Discard(command.Request);
                    continue;
                }
                try
                {
                    command.Run(app);
                }
                catch (Exception ex)
                {
                    McpLog.Error("Ошибка выполнения команды", ex);
                }
            }
        }

        public void Clear()
        {
            while (_queue.TryDequeue(out var command)) Discard(command.Request);
        }

        private static void Discard(McpRequest request) =>
            McpLog.Info($"отброшено: {request.CommandName} {request.RequestId}");

        public string GetName() => "AerBIM MCP command queue";
    }
}
