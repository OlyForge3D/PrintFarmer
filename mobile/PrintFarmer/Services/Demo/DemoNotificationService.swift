import Foundation

// MARK: - Demo Notification Service

final class DemoNotificationService: NotificationServiceProtocol, @unchecked Sendable {
    private var notifications = DemoData.notifications
    private let unavailableContent: Set<DemoUnavailableContent>

    init(unavailableContent: Set<DemoUnavailableContent> = []) {
        self.unavailableContent = unavailableContent
    }

    func listNotifications(limit: Int?) async throws -> [AppNotification] {
        if unavailableContent.contains(.notificationsFail) { throw DemoUnavailableContentError() }
        if unavailableContent.contains(.notificationsEmpty) { return [] }
        let max = limit ?? 50
        return Array(notifications.prefix(max))
    }

    func getUnreadCount() async throws -> Int {
        if unavailableContent.contains(.notificationsEmpty) { return 0 }
        return notifications.filter { !$0.isRead }.count
    }

    func markRead(id: String) async throws {
        // No-op in demo
    }

    func markAllRead(ids: [String]) async throws {
        // No-op in demo
    }

    func delete(id: String) async throws {
        // No-op in demo
    }

}
