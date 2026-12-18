import { useEffect, useRef, useState } from 'react';
import { ActivityIndicator, Pressable, StyleSheet, Text, TextInput, View, type TextInputProps } from 'react-native';
import type { Rating } from './api';

const COLORS: Record<Rating, string> = { green: '#1a7f37', yellow: '#9a6700', red: '#cf222e', unknown: '#6e7781' };

export function RatingBadge({ rating, label }: { rating: Rating; label?: string }) {
  return (
    <Text style={[styles.badge, { color: COLORS[rating] }]}>
      ● {label ? `${label}: ` : ''}{rating.toUpperCase()}
    </Text>
  );
}

export function Button({ title, onPress, disabled, busy }: { title: string; onPress: () => void; disabled?: boolean; busy?: boolean }) {
  return (
    <Pressable
      accessibilityRole="button"
      onPress={onPress}
      disabled={disabled || busy}
      style={({ pressed }) => [styles.button, (disabled || busy) && styles.buttonDisabled, pressed && styles.buttonPressed]}>
      {busy ? <ActivityIndicator color="#fff" /> : <Text style={styles.buttonText}>{title}</Text>}
    </Pressable>
  );
}

export function Input(props: TextInputProps) {
  return <TextInput autoCapitalize="none" autoCorrect={false} placeholderTextColor="#8c959f" {...props} style={[styles.input, props.style]} />;
}

export function Section({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <View style={styles.section}>
      <Text style={styles.sectionTitle}>{title}</Text>
      {children}
    </View>
  );
}

export const ErrorText = ({ message }: { message: string | null }) =>
  message ? <Text style={styles.error}>{message}</Text> : null;

export const Hint = ({ children }: { children: React.ReactNode }) => <Text style={styles.hint}>{children}</Text>;

/** Collapsed by default: a "Why this rating?" toggle that expands into the list of reasons. */
export function Reasons({ reasons }: { reasons: string[] }) {
  const [open, setOpen] = useState(false);
  if (reasons.length === 0) return null;
  return (
    <View>
      <Pressable accessibilityRole="button" onPress={() => setOpen(!open)} hitSlop={8}>
        <Text style={styles.link}>{open ? '▾ Hide reasons' : '▸ Why this rating?'}</Text>
      </Pressable>
      {open && reasons.map((r) => <Text key={r} style={styles.reason}>• {r}</Text>)}
    </View>
  );
}

/** "Checked n of N commenters" with a bar; a spinner until the total is known. */
export function Progress({ checked, total, label }: { checked: number; total: number; label: string }) {
  if (total <= 0) {
    return (
      <View style={styles.row}>
        <ActivityIndicator />
        <Hint>{label}…</Hint>
      </View>
    );
  }
  const share = Math.min(1, checked / total);
  return (
    <View style={{ gap: 4 }} accessibilityRole="progressbar"
      accessibilityValue={{ min: 0, max: total, now: checked }}>
      <View style={styles.progressTrack}>
        <View style={[styles.progressFill, { width: `${share * 100}%` }]} />
      </View>
      <Hint>{label}: checked {checked} of {total} commenters</Hint>
    </View>
  );
}

export const percent = (share: number | null | undefined) => (share == null ? '–' : `${Math.round(share * 100)}%`);

/** Calls `tick` every `ms` while `active`; stops when it returns true or the component unmounts. */
export function usePolling(active: boolean, ms: number, tick: () => Promise<boolean>) {
  const tickRef = useRef(tick);
  useEffect(() => {
    tickRef.current = tick; // always call the latest tick, without restarting the timer
  });
  useEffect(() => {
    if (!active) return;
    let stopped = false;
    let timer: ReturnType<typeof setTimeout>;
    const run = async () => {
      let done = false;
      try {
        done = await tickRef.current();
      } catch {
        done = true;
      }
      if (!stopped && !done) timer = setTimeout(run, ms);
    };
    timer = setTimeout(run, ms);
    return () => {
      stopped = true;
      clearTimeout(timer);
    };
  }, [active, ms]);
}

export const styles = StyleSheet.create({
  section: { backgroundColor: '#fff', borderRadius: 10, padding: 14, marginBottom: 16, gap: 8 },
  sectionTitle: { fontSize: 18, fontWeight: '600' },
  input: { borderWidth: 1, borderColor: '#d0d7de', borderRadius: 8, paddingHorizontal: 10, paddingVertical: 8, fontSize: 16, backgroundColor: '#fff' },
  button: { backgroundColor: '#0969da', borderRadius: 8, paddingVertical: 10, paddingHorizontal: 14, alignItems: 'center' },
  buttonDisabled: { backgroundColor: '#8c959f' },
  buttonPressed: { opacity: 0.8 },
  buttonText: { color: '#fff', fontWeight: '600', fontSize: 15 },
  badge: { fontSize: 16, fontWeight: '700' },
  error: { color: '#cf222e' },
  hint: { color: '#57606a', fontSize: 13 },
  row: { flexDirection: 'row', gap: 8, alignItems: 'center' },
  grow: { flex: 1 },
  link: { color: '#0969da', fontWeight: '600', paddingVertical: 2 },
  reason: { fontSize: 13, marginLeft: 8, marginTop: 2 },
  progressTrack: { height: 8, borderRadius: 4, backgroundColor: '#eaeef2', overflow: 'hidden' },
  progressFill: { height: '100%', borderRadius: 4, backgroundColor: '#0969da' },
});
