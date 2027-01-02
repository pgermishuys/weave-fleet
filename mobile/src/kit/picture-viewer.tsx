import { useEffect, useState } from "react";
import { Image, Modal, Pressable, useWindowDimensions } from "react-native";
import { useSafeAreaInsets } from "react-native-safe-area-context";
import { fitPicture, type Size } from "./picture-viewer-core";

const MARGIN = 12;

/** A picture over everything, fitted to the screen. A tap anywhere closes it, and so does Back on Android. */
export function PictureViewer({ picture, onClose }: { picture: { uri: string; name: string } | null; onClose: () => void }) {
  const { width, height } = useWindowDimensions();
  const insets = useSafeAreaInsets();
  const [size, setSize] = useState<Size | null>(null);
  useEffect(() => setSize(null), [picture?.uri]);
  if (!picture) return null;
  const box = { width: width - MARGIN * 2, height: height - insets.top - insets.bottom - MARGIN * 2 };
  const shown = fitPicture(size, box);
  return (
    <Modal transparent visible animationType="fade" onRequestClose={onClose} statusBarTranslucent>
      {/* Photos read best on black, whatever the theme. */}
      <Pressable
        testID="picture-viewer" onPress={onClose} accessibilityRole="button" accessibilityLabel={`${picture.name}. Tap to close`}
        style={{ flex: 1, alignItems: "center", justifyContent: "center", backgroundColor: "rgba(0,0,0,0.94)" }}
      >
        <Image
          source={{ uri: picture.uri }} resizeMode="contain" accessibilityIgnoresInvertColors
          onLoad={(e) => setSize({ width: e.nativeEvent.source.width, height: e.nativeEvent.source.height })}
          style={{ width: shown.width, height: shown.height }}
        />
      </Pressable>
    </Modal>
  );
}
