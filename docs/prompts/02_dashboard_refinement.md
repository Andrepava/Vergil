# 02 Dashboard Refinement

Refine the existing VERGIL dashboard design.

Preserve the application identity, dark graphite and blue color palette, navigation structure, and previously defined functional requirements.

The current design feels outdated, excessively industrial, visually cluttered and unnecessarily dense.

We want a contemporary professional desktop application, not a legacy server administration console.

### Typography

- Replace the current typography with Inter.
- Use modern sans-serif typography throughout the interface.
- Use tabular numerals for live hardware metrics.
- Reserve JetBrains Mono for technical tables and logs.
- Ensure that all fonts are properly loaded.
- Include appropriate sans-serif fallback fonts.
- Avoid serif typography entirely.
- Avoid excessive uppercase text and letter spacing.

### Visual direction

Take inspiration from the visual clarity of contemporary applications such as Linear and Raycast, without directly copying their interfaces.

- Clean and refined surfaces.
- Strong visual hierarchy.
- Moderate information density.
- Generous but efficient spacing.
- Subtle panel borders.
- Restrained 6–8px corner radii.
- Clear, prominent numerical values.
- Minimal outline icons.
- No excessive decorations, gradients or glow effects.

### Branding

Replace the existing logo with an original, geometric, angular V symbol.

The logo should use a sharp, symmetrical silhouette, with two wide diagonal strokes forming a V and a smaller central angular detail.

Use a flat steel-blue color.

The logo must be suitable for small application icons and should be implemented as an inline SVG rather than an externally hosted image.

Display only:

VERGIL

Hardware Monitoring & System Management

Do not include slogans or marketing taglines.

### Dashboard simplification

The Dashboard must provide an immediately understandable overview of the computer, rather than exposing every available hardware sensor.

Limit the primary Dashboard to:

1. Four compact overview cards:
   - CPU: current temperature and utilization.
   - GPU: current temperature and utilization.
   - RAM: memory utilization and capacity.
   - Storage: capacity utilization and available space.

2. One prominent temperature history chart.

3. A compact notification area showing relevant active warnings.

4. A small quick-action section for diagnostics and hardware details.

5. Optional compact battery and power information, visible only when supported hardware is detected.

Keep detailed sensor readings, clock frequencies, power consumption, SMART information, network statistics, process lists and extensive activity logs in their corresponding dedicated sections.

Do not remove these features from the overall product. Move them out of the main Dashboard.

### Navigation

Keep the existing seven navigation items.

Reduce the visual weight and width of the sidebar.

Remove technical implementation labels such as daemon status, IPC transport and polling intervals from the main interface.

Remove unnecessary user profile avatars and account-related elements. VERGIL is a local application without user accounts.

Use simple terminology:

- Dashboard
- Temperature history
- Notifications
- Recent activity
- Quick actions
- Monitoring active

Avoid artificial technical expressions such as "Integrated Thermal Telemetry Matrix" or "Host Monitoring System".

### Technical design constraints

- Use realistic but clearly illustrative hardware data.
- Do not invent a product version.
- Do not invent hardware health percentages.
- Do not use a universal critical temperature threshold for different hardware components.
- Do not imply that unavailable sensors are functioning normally.
- Preserve all previously defined safety guardrails.
- Do not include firmware, overclocking, undervolting or hardware tuning controls.
- Do not introduce automatic system-modifying maintenance operations.
- Ensure the layout adapts to laptops, desktops and multiple hardware configurations.

### Expected result

Generate a redesigned high-fidelity desktop Dashboard at 1440 × 900.

The essential overview should fit within the main viewport without requiring scrolling.

The interface must feel contemporary, understated, professional and easy to understand at a glance.

Prioritize clarity over information density.

Update the design system documentation to reflect the new visual direction.
