import * as DocumentPicker from 'expo-document-picker';
import { useState } from 'react';
import { ActivityIndicator, Linking, Text, View } from 'react-native';
import { ApiError, lookupVideoByFile, lookupVideoByLink, videoStatus, type VideoResult } from './api';
import { Button, ErrorText, Hint, Input, RatingBadge, Section, percent, styles, usePolling } from './ui';

type Picked = { uri: string; name: string };

export function VideoSection() {
  const [link, setLink] = useState('');
  const [file, setFile] = useState<Picked | null>(null);
  const [username, setUsername] = useState('');
  const [comments, setComments] = useState('');
  const [needComments, setNeedComments] = useState(false);
  const [result, setResult] = useState<VideoResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const submit = async (kind: 'link' | 'file') => {
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      const r =
        kind === 'link'
          ? await lookupVideoByLink(link.trim())
          : await lookupVideoByFile(file!, username, comments.split('\n'));
      setResult(r);
      setNeedComments(false);
    } catch (e) {
      if (e instanceof ApiError && e.options.includes('usernameAndComments')) setNeedComments(true);
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  };

  const pickFile = async () => {
    const picked = await DocumentPicker.getDocumentAsync({ type: 'video/*', copyToCacheDirectory: true });
    if (picked.canceled) return;
    const asset = picked.assets[0];
    setFile({ uri: asset.uri, name: asset.name });
    setNeedComments(false);
    setError(null);
  };

  // Commenters we haven't seen are fetched in the background: poll until the score settles.
  usePolling(result?.status === 'updating', 3000, async () => {
    if (!result) return true;
    const r = await videoStatus(result.videoId);
    setResult(r);
    return r.status === 'complete';
  });

  return (
    <Section title="Check a video">
      <View style={styles.row}>
        <Input style={styles.grow} placeholder="TikTok video link" value={link} onChangeText={setLink} keyboardType="url" />
        <Button title="Go" onPress={() => submit('link')} disabled={!link.trim()} busy={busy && !file} />
      </View>

      <Hint>…or upload a saved video. We read the video id from its file name.</Hint>
      <Button title={file ? `File: ${file.name}` : 'Choose a video file'} onPress={pickFile} />
      {file && (
        <>
          <Input placeholder="Creator's @username (required)" value={username} onChangeText={setUsername} />
          {needComments && (
            <>
              <Hint>Paste 2–5 comments you can see on the video, one per line, so we can find it.</Hint>
              <Input multiline style={{ minHeight: 90, textAlignVertical: 'top' }} value={comments} onChangeText={setComments} />
            </>
          )}
          <Button title="Check uploaded video" onPress={() => submit('file')} disabled={!username.trim()} busy={busy} />
        </>
      )}
      <ErrorText message={error} />

      {result && (
        <View style={{ gap: 4 }}>
          <Text style={{ color: '#0969da' }} onPress={() => Linking.openURL(result.link)}>
            @{result.owner} · video …{result.videoId.slice(-8)}
          </Text>
          {result.status === 'updating' ? (
            <View style={styles.row}>
              <ActivityIndicator />
              <Hint>Analyzing…</Hint>
            </View>
          ) : (
            <>
              <RatingBadge label="Video" rating={result.rating} />
              <Hint>
                {result.botShare != null
                  ? `${percent(result.botShare)} suspected bots`
                  : 'Not enough comments to score this video'}
              </Hint>
            </>
          )}
        </View>
      )}
    </Section>
  );
}
