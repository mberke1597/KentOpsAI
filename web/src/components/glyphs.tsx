// Small inline SVG glyphs from the design (sun, moon, bell, logo, tiles). Decorative: aria-hidden.
interface GlyphProps {
  size?: number
}

const Svg = ({ size = 20, path }: GlyphProps & { path: string }) => (
  <svg width={size} height={size} viewBox="0 0 24 24" fill="currentColor" aria-hidden="true" focusable="false">
    <path d={path} />
  </svg>
)

export const SunGlyph = (p: GlyphProps) => (
  <Svg {...p} path="M12 7a5 5 0 1 0 0 10 5 5 0 0 0 0-10zM11 1h2v3h-2zM11 20h2v3h-2zM1 11h3v2H1zM20 11h3v2h-3zM4.2 5.6l1.4-1.4 2.1 2.1-1.4 1.4zM16.3 17.7l1.4-1.4 2.1 2.1-1.4 1.4zM4.2 18.4l2.1-2.1 1.4 1.4-2.1 2.1zM16.3 6.3l2.1-2.1 1.4 1.4-2.1 2.1z" />
)
export const MoonGlyph = (p: GlyphProps) => <Svg {...p} path="M21 12.8A9 9 0 1 1 11.2 3 7 7 0 0 0 21 12.8z" />
export const BellGlyph = (p: GlyphProps) => (
  <Svg size={24} {...p} path="M12 22a2 2 0 0 0 2-2h-4a2 2 0 0 0 2 2zm6-6V11c0-3.1-1.6-5.6-4.5-6.3V4a1.5 1.5 0 0 0-3 0v.7C7.6 5.4 6 7.9 6 11v5l-2 2v1h16v-1z" />
)
export const LogoGlyph = (p: GlyphProps) => (
  <Svg size={18} {...p} path="M12 2 3 7v10l9 5 9-5V7zm0 3.2 5.8 3.2L12 11.6 6.2 8.4zM5 9.9l6 3.3v6.6l-6-3.3zm8 9.9v-6.6l6-3.3v6.6z" />
)
export const GridGlyph = (p: GlyphProps) => <Svg {...p} path="M3 3h8v8H3zm10 0h8v5h-8zM3 13h8v8H3zm10-3h8v11h-8z" />
export const WarnGlyph = (p: GlyphProps) => <Svg size={64} {...p} path="M1 21h22L12 2zm12-3h-2v-2h2zm0-4h-2v-4h2z" />
export const FunnelGlyph = (p: GlyphProps) => <Svg size={64} {...p} path="M3 4h18l-7 8v6l-4 2v-8z" />
export const ChipGlyph = (p: GlyphProps) => (
  <Svg size={64} {...p} path="M9 2v2H7a3 3 0 0 0-3 3v2H2v2h2v2H2v2h2v2a3 3 0 0 0 3 3h2v2h2v-2h2v2h2v-2h2a3 3 0 0 0 3-3v-2h2v-2h-2v-2h2V9h-2V7a3 3 0 0 0-3-3h-2V2h-2v2h-2V2zm-1 6h8v8H8z" />
)
