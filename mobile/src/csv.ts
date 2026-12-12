import { File, Paths } from 'expo-file-system';
import * as Sharing from 'expo-sharing';
import { Linking } from 'react-native';
import type { Report } from './api';

/**
 * Real download: opens the CSV link in the phone's browser. The server sends it as an attachment,
 * so the browser saves it to Downloads, and from there it opens in Excel, Sheets, etc.
 * (The share sheet only offers apps that accept shared files, which often excludes Excel on Android.)
 */
export async function downloadCsv(report: Report): Promise<void> {
  await Linking.openURL(report.csvUrl);
}

/** Alternative: fetch into the app's cache and open the share sheet (email, Drive, Save to Files, …). */
export async function shareCsv(report: Report): Promise<void> {
  const target = new File(Paths.cache, `bot-report-${report.username}-${report.id}.csv`);
  if (target.exists) target.delete();
  const file = await File.downloadFileAsync(report.csvUrl, target);
  if (!(await Sharing.isAvailableAsync())) throw new Error('Sharing is not available on this device.');
  await Sharing.shareAsync(file.uri, {
    mimeType: 'text/csv',
    UTI: 'public.comma-separated-values-text',
    dialogTitle: 'Share the CSV',
  });
}
