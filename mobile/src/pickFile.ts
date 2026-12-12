import * as DocumentPicker from 'expo-document-picker';
import { Platform } from 'react-native';

export interface PickedFile {
  uri: string;
  name: string;
  /** True when the picker copied the file into our cache (iOS), so we may delete that copy. */
  isOurCopy: boolean;
}

/**
 * Android: use the picker's content:// URI directly. Expo Go on Android refuses to read the picker's
 * cache copy ("missing read permission"), but content URIs from the system picker are readable.
 * iOS: copy into our cache. That folder is always readable, and the picker's own URL may stop
 * working once it closes.
 */
export async function pickFile(type: string | string[]): Promise<PickedFile | null> {
  const copy = Platform.OS === 'ios';
  const picked = await DocumentPicker.getDocumentAsync({ type, copyToCacheDirectory: copy });
  if (picked.canceled) return null;
  const asset = picked.assets[0];
  return { uri: asset.uri, name: asset.name, isOurCopy: copy };
}
