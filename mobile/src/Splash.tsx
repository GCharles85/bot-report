import * as SplashScreen from 'expo-splash-screen';
import { useEffect, useState } from 'react';
import { AccessibilityInfo, Animated, Easing, Image, StyleSheet, Text } from 'react-native';

const BLUE = '#0969DA';
/** How long the logo stays up, from launch to the main screen being fully visible. */
const TOTAL_MS = 1500;
const FADE_OUT_MS = 300;

// Keep the native splash up until our animated copy is on screen, so there's no blank flash in between.
// Must run at module load, before the first render (Expo docs).
void SplashScreen.preventAutoHideAsync();

/**
 * Launch animation: takes over from the native splash (same blue, same logo), pops the logo, fades in
 * the name, then fades away to reveal the app, which has been loading underneath the whole time.
 */
export function Splash({ onDone }: { onDone: () => void }) {
  // Created once and never replaced (state rather than refs, so render may read them).
  const [scale] = useState(() => new Animated.Value(0.9));
  const [title] = useState(() => new Animated.Value(0));
  const [fade] = useState(() => new Animated.Value(1));
  const [titleY] = useState(() => title.interpolate({ inputRange: [0, 1], outputRange: [8, 0] }));
  const [shown, setShown] = useState(false);

  useEffect(() => {
    if (!shown) return;
    SplashScreen.hide(); // our copy is drawn: swap without a visible change
    let cancelled = false;
    AccessibilityInfo.isReduceMotionEnabled().then((reduceMotion) => {
      if (cancelled) return;
      Animated.sequence([
        Animated.parallel([
          reduceMotion
            ? Animated.timing(scale, { toValue: 1, duration: 0, useNativeDriver: true })
            : Animated.spring(scale, { toValue: 1, friction: 5, tension: 80, useNativeDriver: true }),
          Animated.timing(title, { toValue: 1, duration: 400, delay: 150, easing: Easing.out(Easing.quad), useNativeDriver: true }),
        ]),
        Animated.delay(TOTAL_MS - FADE_OUT_MS - 550),
        Animated.timing(fade, { toValue: 0, duration: FADE_OUT_MS, easing: Easing.in(Easing.quad), useNativeDriver: true }),
      ]).start(() => !cancelled && onDone());
    });
    return () => {
      cancelled = true;
    };
  }, [shown, scale, title, fade, onDone]);

  return (
    <Animated.View style={[StyleSheet.absoluteFill, styles.screen, { opacity: fade }]} onLayout={() => setShown(true)}
      accessible accessibilityLabel="Bot Report">
      <Animated.View style={{ transform: [{ scale }] }}>
        <Image source={require('../assets/splash-icon.png')} style={styles.logo} />
      </Animated.View>
      <Animated.View style={{ opacity: title, transform: [{ translateY: titleY }] }}>
        <Text style={styles.name}>Bot Report</Text>
      </Animated.View>
    </Animated.View>
  );
}

const styles = StyleSheet.create({
  screen: { backgroundColor: BLUE, alignItems: 'center', justifyContent: 'center' },
  logo: { width: 240, height: 240 },
  name: { color: 'white', fontSize: 28, fontWeight: '700', letterSpacing: 0.5, marginTop: -24 },
});
