import { useEffect, useRef, useState } from "react";
import { api, getToken, NOTIFICATIONS_BASE, type NotificationItem } from "../api";

export default function NotificationBell() {
  const [items, setItems] = useState<NotificationItem[]>([]);
  const [unread, setUnread] = useState(0);
  const [open, setOpen] = useState(false);
  const knownIds = useRef(new Set<string>());

  useEffect(() => {
    let disposed = false;
    let connection: any;
    let retryTimer: ReturnType<typeof setTimeout> | undefined;
    const refresh = async () => {
      try {
        const result = await api.notifications();
        if (!disposed) {
          knownIds.current = new Set(result.items.map(item => item.id));
          setItems(result.items); setUnread(result.unreadCount);
        }
      } catch { /* keep notifications available when the notification service restarts */ }
    };
    void refresh();

    async function connect() {
      if (disposed) return;
      try {
        const mod: any = await import("@microsoft/signalr");
        const SignalR = mod.default ?? mod;
        connection = new SignalR.HubConnectionBuilder()
          .withUrl(`${NOTIFICATIONS_BASE}/hubs/notifications`, { accessTokenFactory: () => getToken() ?? "" })
          .withAutomaticReconnect()
          .build();
        connection.on("NotificationReceived", (item: NotificationItem) => {
          if (disposed || knownIds.current.has(item.id)) return;
          knownIds.current.add(item.id);
          setItems(current => [item, ...current].slice(0, 40));
          if (!item.readAt) setUnread(count => count + 1);
        });
        connection.onreconnected(() => void refresh());
        await connection.start();
        await refresh();
      } catch {
        if (connection) { await connection.stop().catch(() => undefined); connection = undefined; }
        if (!disposed) retryTimer = setTimeout(() => void connect(), 5000);
      }
    }
    void connect();
    return () => { disposed = true; if (retryTimer) clearTimeout(retryTimer); if (connection) void connection.stop(); };
  }, []);

  async function openNotification(item: NotificationItem) {
    try {
      if (!item.readAt) {
        await api.markNotificationRead(item.id);
        setItems(current => current.map(value => value.id === item.id ? { ...value, readAt: new Date().toISOString() } : value));
        setUnread(count => Math.max(0, count - 1));
      }
    } finally {
      setOpen(false);
      window.location.assign(item.targetUrl);
    }
  }

  async function markAllRead() {
    await api.markAllNotificationsRead();
    const readAt = new Date().toISOString();
    setItems(current => current.map(item => ({ ...item, readAt: item.readAt ?? readAt })));
    setUnread(0);
  }

  return <div className="notification-area">
    <button className="notification-trigger" aria-label={`Уведомления: ${unread} непрочитанных`} aria-expanded={open} onClick={() => setOpen(value => !value)}>
      <svg aria-hidden="true" viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round"><path d="M18 8a6 6 0 0 0-12 0c0 7-3 7-3 9h18c0-2-3-2-3-9" /><path d="M10 21h4" /></svg>{unread > 0 && <span className="notification-count">{unread > 99 ? "99+" : unread}</span>}
    </button>
    {open && <section className="notification-popover" aria-label="Уведомления">
      <header className="notification-popover-header"><div><strong>Уведомления</strong><span>{unread ? `${unread} новых` : "Всё прочитано"}</span></div>{unread > 0 && <button className="text-button" onClick={() => void markAllRead()}>Прочитать все</button>}</header>
      <div className="notification-list">
        {items.length === 0 ? <p className="notification-empty">Пока нет уведомлений</p> : items.map(item => <button className={`notification-item ${item.readAt ? "" : "unread"}`} key={item.id} onClick={() => void openNotification(item)}>
          <span className="notification-dot" /><span className="notification-copy"><strong>{item.title}</strong><span>{item.message}</span><time>{new Date(item.createdAt).toLocaleString("ru-RU", { dateStyle: "short", timeStyle: "short" })}</time></span>
        </button>)}
      </div>
    </section>}
  </div>;
}
