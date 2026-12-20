import { useEffect, useState } from 'react';
import { Linking, Text, View } from 'react-native';
import { ApiError, lookupVideoByFile, lookupVideoByLink, videoStatus, type VideoResult } from './api';
import { getPushToken, useOnScreen } from './notifications';
import { pickFile as pickDocument } from './pickFile';
import { Button, ErrorText, Hint, Input, Progress, RatingBadge, Section, percent, styles, usePolling } from './ui';

type Picked = { uri: string; name: string };

/** `open`: a tapped "video check is ready" notification; shows that video's result. */
export function VideoSection({ open }: { open?: { videoId: string; key: string } | null }) {
  const [link, setLink] = useState('');
  const [file, setFile] = useState<Picked | null>(null);
  const [username, setUsername] = useState('');
  const [comments, setComments] = useState('');
  const [needComments, setNeedComments] = useState(false);
  const [result, setResult] = useState<VideoResult | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // This video's result is on screen: a notification for it needs no banner.
  useOnScreen(result ? { type: 'video', videoId: result.videoId } : null);

  const submit = async (kind: 'link' | 'file') => {
    setBusy(true);
    setError(null);
    setResult(null);
    try {
      // First time: asks permission to notify when the score is ready (it keeps running if the app is closed).
      const pushToken = await getPushToken();
      const r =
        kind === 'link'
          ? await lookupVideoByLink(link.trim(), pushToken)
          : await lookupVideoByFile(file!, username, comments.split('\n'), pushToken);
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
    const picked = await pickDocument('video/*');
    if (!picked) return;
    setFile({ uri: picked.uri, name: picked.name });
    setNeedComments(false);
    setError(null);
  };

  // Opened from a notification: show that video's finished result.
  useEffect(() => {
    if (!open) return;
    videoStatus(open.videoId)
      .then((r) => {
        setError(null);
        setResult(r);
      })
      .catch((e) => setError(e instanceof Error ? e.message : String(e)));
    // Runs once per tapped notification (keyed), not whenever the object changes identity.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open?.key]);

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
            <Progress label="Analyzing" checked={result.commentersChecked} total={result.commentersTotal} />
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
