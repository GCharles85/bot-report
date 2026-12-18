import Constants, { ExecutionEnvironment } from 'expo-constants';
import * as Notifications from 'expo-notifications';
import { AndroidImportance } from 'expo-notifications';
import { useMemo } from 'react';
import { Platform } from 'react-native';

/** Must match the channelId the server sends (backend Notifications/PushNotifications.cs). */
const CHANNEL_ID = 'reports';

// While the app is open, the progress bar already shows the result, so don't pop a banner too.
Notifications.setNotificationHandler({
  handleNotification: async () => ({
    shouldShowBanner: false,
    shouldShowList: false,
    shouldPlaySound: false,
    shouldSetBadge: false,
  }),
});

let tokenRequest: Promise<string | null> | null = null;

/**
 * The phone's Expo push token, asking for permission the first time (Android 13+ shows a prompt).
 * Null when notifications aren't possible: permission declined, Expo Go (no remote push on Android
 * since SDK 53), web, or no EAS project id. The lookup then works as before, just without a notification.
 */
export function getPushToken(): Promise<string | null> {
  tokenRequest ??= fetchPushToken().catch((e) => {
    console.warn('Notifications unavailable:', e instanceof Error ? e.message : e);
    return null;
  });
  return tokenRequest;
}

async function fetchPushToken(): Promise<string | null> {
  if (Platform.OS === 'web') return null;
  if (Constants.executionEnvironment === ExecutionEnvironment.StoreClient) return null; // Expo Go

  // Android: a channel must exist before the permission prompt can show and before a token is issued.
  if (Platform.OS === 'android') {
    await Notifications.setNotificationChannelAsync(CHANNEL_ID, {
      name: 'Finished reports',
      description: 'When an audience report or video check you started is ready',
      importance: AndroidImportance.HIGH,
    });
  }

  let { status, canAskAgain } = await Notifications.getPermissionsAsync();
  if (status !== 'granted' && canAskAgain) ({ status } = await Notifications.requestPermissionsAsync());
  if (status !== 'granted') return null;

  const projectId = Constants.expoConfig?.extra?.eas?.projectId ?? Constants.easConfig?.projectId;
  if (!projectId) {
    console.warn('No EAS projectId in app.json (run `eas init`): notifications are off.');
    return null;
  }
  return (await Notifications.getExpoPushTokenAsync({ projectId })).data;
}

/** What a tapped notification asks the app to show. `key` changes on every tap, even for the same item. */
export type OpenTarget =
  | { type: 'audience'; username: string; key: string }
  | { type: 'video'; videoId: string; key: string };

/**
 * The result the last tapped notification points at, including the one that launched the app.
 * Screens react to `key`, so each notification is handled once however often the app re-renders.
 */
export function useNotificationTarget(): OpenTarget | null {
  const response = Notifications.useLastNotificationResponse();
  return useMemo(() => {
    if (!response || response.actionIdentifier !== Notifications.DEFAULT_ACTION_IDENTIFIER) return null;
    const key = response.notification.request.identifier;
    const data = response.notification.request.content.data ?? {};
    if (data.type === 'audience' && typeof data.username === 'string') return { type: 'audience', username: data.username, key };
    if (data.type === 'video' && typeof data.videoId === 'string') return { type: 'video', videoId: data.videoId, key };
    return null;
  }, [response]);
}
