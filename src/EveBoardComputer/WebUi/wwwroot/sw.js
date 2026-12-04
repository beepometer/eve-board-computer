self.addEventListener("push", event => {
  const { title, body, tag, link } = event.data.json();
  event.waitUntil(self.registration.showNotification(title, {
    body, tag, icon: "/icon-192.png", data: /^\/#event=[a-f0-9]{32}$/i.test(link) ? link : "/"
  }));
});

self.addEventListener("notificationclick", event => {
  event.notification.close();
  const url = new URL(event.notification.data || "/", self.location.origin);
  event.waitUntil((async () => {
    const windows = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    const board = windows.find(client => new URL(client.url).origin === url.origin);
    if (board) {
      const target = await board.navigate(url.href);
      if (target) return target.focus();
    }
    return self.clients.openWindow(url.href);
  })());
});
