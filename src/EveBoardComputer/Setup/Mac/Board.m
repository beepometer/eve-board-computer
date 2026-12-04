#import <Foundation/Foundation.h>
#import <UserNotifications/UserNotifications.h>
#import <ServiceManagement/ServiceManagement.h>
#import <Security/Security.h>

typedef void (*board_callback)(int64_t, int);
static board_callback respond;
static NSString *const stopCategory = @"board-reroute";
static NSString *const openCategory = @"board-event";

int ebc_bundle(void) {
    NSBundle *bundle = NSBundle.mainBundle;
    if (![bundle.bundleIdentifier isEqualToString:@"com.beepometer.eve-board-computer"] ||
        ![bundle.bundleURL.pathExtension isEqualToString:@"app"]) return 0;
    SecCodeRef code = NULL;
    if (SecCodeCopySelf(kSecCSDefaultFlags, &code) != errSecSuccess) return 0;
    OSStatus status = SecCodeCheckValidity(code, kSecCSDefaultFlags, NULL);
    CFRelease(code);
    return status == errSecSuccess;
}

int ebc_login(int operation) {
    if (@available(macOS 13.0, *)) {
        SMAppService *service = SMAppService.mainAppService;
        NSError *error = nil;
        BOOL registered = service.status == SMAppServiceStatusEnabled || service.status == SMAppServiceStatusRequiresApproval;
        if (operation == 1 && !registered && ![service registerAndReturnError:&error])
            return service.status == SMAppServiceStatusRequiresApproval ? (int)service.status : -1;
        if (operation == 0) {
            if (!registered) return 0;
            if (![service unregisterAndReturnError:&error]) return -1;
        }
        return (int)service.status;
    }
    return -1;
}

@interface BoardDelegate : NSObject <UNUserNotificationCenterDelegate>
@end
@implementation BoardDelegate
- (void)userNotificationCenter:(UNUserNotificationCenter *)center willPresentNotification:(UNNotification *)notification
         withCompletionHandler:(void (^)(UNNotificationPresentationOptions))completion {
    completion(UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList);
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)center didReceiveNotificationResponse:(UNNotificationResponse *)response
         withCompletionHandler:(void (^)(void))completion {
    NSString *action = response.actionIdentifier;
    BOOL stop = [response.notification.request.content.categoryIdentifier isEqualToString:stopCategory];
    if (respond && ([action isEqualToString:@"board-action"] || (!stop && [action isEqualToString:UNNotificationDefaultActionIdentifier])))
        respond(response.notification.request.identifier.longLongValue, 1);
    completion();
}
@end

static NSMutableSet<NSString *> *pending;
void ebc_notify(int64_t token, const char *title, const char *body, const char *button, board_callback callback) {
    static BoardDelegate *delegate;
    UNUserNotificationCenter *center = UNUserNotificationCenter.currentNotificationCenter;
    if (!delegate) {
        respond = callback;
        pending = [NSMutableSet set];
        delegate = [BoardDelegate new];
        center.delegate = delegate;
        NSMutableSet *categories = [NSMutableSet set];
        for (NSString *label in @[@"Open", @"Stop"]) {
            UNNotificationAction *action = [UNNotificationAction actionWithIdentifier:@"board-action" title:label options:0];
            [categories addObject:[UNNotificationCategory categoryWithIdentifier:[label isEqualToString:@"Stop"] ? stopCategory : openCategory
                actions:@[action] intentIdentifiers:@[] options:0]];
        }
        [center setNotificationCategories:categories];
    }
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = @(title);
    content.body = @(body);
    if (button) content.categoryIdentifier = strcmp(button, "Stop") == 0 ? stopCategory : openCategory;
    NSString *key = [@(token) stringValue];
    [pending addObject:key];
    [center requestAuthorizationWithOptions:UNAuthorizationOptionAlert completionHandler:^(BOOL granted, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            if (![pending containsObject:key]) return;
            if (!granted || error) { callback(token, -1); return; }
            UNNotificationRequest *request = [UNNotificationRequest requestWithIdentifier:key content:content trigger:nil];
            [center addNotificationRequest:request withCompletionHandler:^(NSError *failure) {
                dispatch_async(dispatch_get_main_queue(), ^{
                    if (![pending containsObject:key]) [UNUserNotificationCenter.currentNotificationCenter removeDeliveredNotificationsWithIdentifiers:@[key]];
                    else if (failure) callback(token, -1);
                });
            }];
        });
    }];
}
void ebc_remove(int64_t token) {
    NSString *key = [@(token) stringValue];
    [pending removeObject:key];
    UNUserNotificationCenter *center = UNUserNotificationCenter.currentNotificationCenter;
    [center removePendingNotificationRequestsWithIdentifiers:@[key]];
    [center removeDeliveredNotificationsWithIdentifiers:@[key]];
}
