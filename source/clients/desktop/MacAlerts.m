#import <Foundation/Foundation.h>
#import <UserNotifications/UserNotifications.h>

__attribute__((visibility("default")))
void cercano_request(void (*callback)(int))
{
    [[UNUserNotificationCenter currentNotificationCenter]
        requestAuthorizationWithOptions:UNAuthorizationOptionAlert
                       completionHandler:^(BOOL granted, NSError *error) {
        callback(granted && error == nil ? 1 : 0);
    }];
}

__attribute__((visibility("default")))
void cercano_notify(void)
{
    UNMutableNotificationContent *content = [[UNMutableNotificationContent alloc] init];
    content.title = @"Cercano needs your attention";
    UNNotificationRequest *request = [UNNotificationRequest
        requestWithIdentifier:@"ai.cercano.desktop.attention"
                      content:content
                      trigger:nil];
    [[UNUserNotificationCenter currentNotificationCenter]
        addNotificationRequest:request withCompletionHandler:nil];
}
