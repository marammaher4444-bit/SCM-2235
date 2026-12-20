
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ServiceA.Services
{
    public class ResourceWebSocketManager
    {
        private readonly ConcurrentDictionary<
            string,
            ConcurrentDictionary<Guid, WebSocket>
        > _subscribers = new();

        public void Subscribe(string resourceId, WebSocket socket)
        {
            var clients = _subscribers.GetOrAdd(
                resourceId,
                _ => new ConcurrentDictionary<Guid, WebSocket>()
            );

            clients.TryAdd(Guid.NewGuid(), socket);
        }

        public void Unsubscribe(string resourceId, WebSocket socket)
        {
            if (!_subscribers.TryGetValue(resourceId, out var clients))
                return;

            foreach (var client in clients)
            {
                if (ReferenceEquals(client.Value, socket))
                    clients.TryRemove(client.Key, out _);
            }

            if (clients.IsEmpty)
                _subscribers.TryRemove(resourceId, out _);
        }

        public async Task NotifyAsync(
            string resourceId,
            object notification)
        {
            if (!_subscribers.TryGetValue(resourceId, out var clients))
                return;

            byte[] bytes = Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(notification)
            );

            foreach (var client in clients.ToArray())
            {
                var socket = client.Value;

                if (socket.State != WebSocketState.Open)
                {
                    clients.TryRemove(client.Key, out _);
                    continue;
                }

                try
                {
                    await socket.SendAsync(
                        new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text,
                        true,
                        CancellationToken.None
                    );
                }
                catch
                {
                    clients.TryRemove(client.Key, out _);
                }
            }

            if (clients.IsEmpty)
                _subscribers.TryRemove(resourceId, out _);
        }
    }
}
