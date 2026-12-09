import * as DocumentPicker from 'expo-document-picker';
import { File } from 'expo-file-system';
import { useState } from 'react';
import { Text, View } from 'react-native';
import { uploadExport, type ExportResult } from './api';
import { extractExport } from './exportExtract';
import { Button, ErrorText, Hint, RatingBadge, Section } from './ui';

export function ExportSection() {
  const [result, setResult] = useState<ExportResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const pickAndUpload = async () => {
    setError(null);
    setResult(null);
    const picked = await DocumentPicker.getDocumentAsync({ type: ['application/json', 'text/plain', '*/*'], copyToCacheDirectory: true });
    if (picked.canceled) return;
    setBusy(true);
    const cached = new File(picked.assets[0].uri);
    try {
      // Read and extract on the phone; only usernames, counts and your comments are sent.
      const payload = extractExport(await cached.text());
      setResult(await uploadExport(payload));
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      // The picker copied the export (with your DMs) into our cache: remove it.
      try { if (cached.exists) cached.delete(); } catch { /* best effort */ }
      setBusy(false);
    }
  };

  return (
    <Section title="Rate yourself from your TikTok data">
      <Hint>
        In TikTok: Settings → Account → Download your data → JSON. Pick the user_data_tiktok.json file here.
        It's read on your phone; only your username, follower/following/post counts and your comments are uploaded.
      </Hint>
      <Button title="Choose export file" onPress={pickAndUpload} busy={busy} />
      <ErrorText message={error} />
      {result && (
        <View style={{ gap: 4 }}>
          <Text style={{ fontWeight: '600' }}>@{result.username}</Text>
          {result.account && <RatingBadge label="You" rating={result.account.rating} />}
          <Hint>{result.commentsStored} of your comments were checked.</Hint>
          {result.account?.reasons.map((r) => <Text key={r} style={{ fontSize: 13 }}>• {r}</Text>)}
        </View>
      )}
    </Section>
  );
}
