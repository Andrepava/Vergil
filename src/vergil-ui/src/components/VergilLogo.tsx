interface VergilLogoProps {
  size?: number;
}

/**
 * Original minimal geometric V logo rendered as a local inline SVG.
 */
export function VergilLogo({ size = 20 }: VergilLogoProps) {
  return (
    <svg
      width={size}
      height={size}
      viewBox="0 0 24 24"
      fill="none"
      stroke="#58A6FF"
      strokeWidth="2.3"
      strokeLinecap="round"
      strokeLinejoin="round"
      aria-hidden="true"
    >
      <path d="M4 4L12 20L20 4" />
      <path d="M8.5 11.5L12 16.5L15.5 11.5" />
    </svg>
  );
}
