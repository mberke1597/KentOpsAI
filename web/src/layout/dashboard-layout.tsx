import { useEffect, useMemo, useState } from 'react'
import * as stylex from '@stylexjs/stylex'
import { Outlet, useLocation, useNavigate, useMatch } from 'react-router'
import { AppShell } from '@astryxdesign/core/AppShell'
import { Badge } from '@astryxdesign/core/Badge'
import { Button } from '@astryxdesign/core/Button'
import { Center } from '@astryxdesign/core/Center'
import { HStack } from '@astryxdesign/core/HStack'
import { SideNav, SideNavItem, SideNavSection } from '@astryxdesign/core/SideNav'
import { Text } from '@astryxdesign/core/Text'
import { ToggleButton, ToggleButtonGroup } from '@astryxdesign/core/ToggleButton'
import { TopNav } from '@astryxdesign/core/TopNav'
import { VStack } from '@astryxdesign/core/VStack'
import { useApps, useOpenIncidents } from '../api/dashboard'
import { LanguageTag } from '../components/language-tag'
import { groupByLanguage } from '../lib/apps'
import { appSolid } from '../components/app-icon'
import { BellGlyph, GridGlyph, LogoGlyph, MoonGlyph, SunGlyph } from '../components/glyphs'
import { useThemeChoice, type ThemeChoice } from '../components/theme-mode'
import { isDemo } from '../demo/mode'
import { dash } from '../i18n/dash'
import { useOpsHub } from '../realtime/use-ops-hub'

const styles = stylex.create({
  logo: {
    width: '1.875rem',
    height: '1.875rem',
    borderRadius: '50%',
    backgroundColor: 'var(--kentops-on-bar)',
    color: 'var(--kentops-bar)',
    flexShrink: 0,
  },
  avatar: {
    width: '2.5rem',
    height: '2.5rem',
    borderRadius: '50%',
    backgroundColor: 'var(--kentops-on-bar)',
    color: 'var(--kentops-bar)',
    flexShrink: 0,
  },
  profile: {
    backgroundColor: 'var(--kentops-navy)',
    color: 'var(--kentops-on-solid)',
  },
  profileAvatar: {
    width: '3.625rem',
    height: '3.625rem',
    borderRadius: '50%',
    backgroundColor: 'var(--kentops-on-bar)',
    color: 'var(--kentops-bar)',
    flexShrink: 0,
  },
  dot: { width: '0.625rem', height: '0.625rem', borderRadius: '50%', flexShrink: 0 },
  onlineDot: { width: '0.5rem', height: '0.5rem', borderRadius: '50%', backgroundColor: 'var(--kentops-ok)' },
  hideNarrow: { display: { default: 'flex', '@media (max-width: 860px)': 'none' } },
})

/** Presentation mode: running clock, and a plain statement that part of the data is simulated. */
function LiveClock() {
  const [now, setNow] = useState(() => new Date())
  useEffect(() => {
    const timer = setInterval(() => setNow(new Date()), 1000)
    return () => clearInterval(timer)
  }, [])
  return <>{`● ${dash.liveDemo} · ${clock.format(now)}`}</>
}

const clock = new Intl.DateTimeFormat('tr-TR', { dateStyle: 'long', timeStyle: 'medium', timeZone: 'Europe/Istanbul' })

function ThemeToggle() {
  const { choice, setChoice } = useThemeChoice()
  const effective: ThemeChoice =
    choice ?? (globalThis.matchMedia?.('(prefers-color-scheme: dark)').matches ? 'dark' : 'light')
  return (
    <ToggleButtonGroup
      label={dash.theme.label}
      value={effective}
      onChange={(value) => {
        if (value === 'light' || value === 'dark') setChoice(value)
      }}
    >
      <ToggleButton value="light" label={dash.theme.lightLabel} icon={<SunGlyph />}>
        {dash.theme.light}
      </ToggleButton>
      <ToggleButton value="dark" label={dash.theme.darkLabel} icon={<MoonGlyph />}>
        {dash.theme.dark}
      </ToggleButton>
    </ToggleButtonGroup>
  )
}

function Navigation() {
  const apps = useApps()
  const match = useMatch('/uygulama/:id')
  const onOverview = useMatch({ path: '/', end: true })
  const onOperator = useLocation().pathname.startsWith('/incidents')
  // Ödeme is left out of the menu; its card and table row stay on the overview.
  const groups = useMemo(() => groupByLanguage((apps.data ?? []).filter((a) => a.id !== 'odeme')), [apps.data])
  return (
    <SideNav
      header={
        <HStack gap={3} align="center" padding={4} xstyle={styles.profile}>
          <Center xstyle={styles.profileAvatar}>
            <Text type="large" weight="bold" color="inherit">
              {dash.userInitials}
            </Text>
          </Center>
          <VStack gap={0.5}>
            <Text weight="bold" type="large" color="inherit">
              {dash.role}
            </Text>
            <Text type="supporting" color="inherit">
              {dash.org}
            </Text>
            <HStack gap={1} align="center">
              <Center xstyle={styles.onlineDot}>{null}</Center>
              <Text type="supporting" color="inherit">
                {dash.online}
              </Text>
            </HStack>
          </VStack>
        </HStack>
      }
    >
      <SideNavSection title={dash.nav.section}>
        <SideNavItem label={dash.nav.overview} icon={<GridGlyph />} href="/" isSelected={Boolean(onOverview)} />
        <SideNavItem label={dash.nav.operator} href="/incidents" isSelected={onOperator} />
      </SideNavSection>
      <SideNavSection title={dash.nav.byLanguage}>
        {groups.map((group) => {
          const open = group.apps.reduce((sum, a) => sum + a.openIncidents, 0)
          return (
            <SideNavItem
              key={group.language}
              label={`${group.language} · ${dash.nav.apps(group.apps.length)}`}
              icon={
                <LanguageTag language={group.language} />
              }
              endContent={open ? <Badge label={String(open)} /> : undefined}
              collapsible={{ defaultIsCollapsed: false }}
            >
              {group.apps.map((app) => (
                <SideNavItem
                  key={app.id}
                  label={app.name}
                  href={`/uygulama/${app.id}`}
                  isSelected={match?.params.id === app.id}
                  icon={<Center xstyle={[styles.dot, appSolid[app.id]]}>{null}</Center>}
                  endContent={app.openIncidents ? <Badge label={String(app.openIncidents)} /> : undefined}
                />
              ))}
            </SideNavItem>
          )
        })}
      </SideNavSection>
    </SideNav>
  )
}

function TopBar() {
  const navigate = useNavigate()
  const incidents = useOpenIncidents()
  const count = incidents.data?.length ?? 0
  return (
    <TopNav
      label={dash.brand}
      heading={
        <HStack gap={2} align="center">
          <Center xstyle={styles.logo}>
            <LogoGlyph />
          </Center>
          <Text type="large" weight="medium" color="inherit">
            {dash.brand}
          </Text>
        </HStack>
      }
      endContent={
        <HStack gap={3} align="center">
          <Text type="supporting" color="inherit" xstyle={styles.hideNarrow}>
            {isDemo ? <LiveClock /> : dash.nowPill}
          </Text>
          <ThemeToggle />
          <Button
            label={dash.bell}
            isIconOnly
            variant="ghost"
            icon={<BellGlyph />}
            tooltip={dash.bell}
            onClick={() => {
              navigate('/')
              setTimeout(() => document.getElementById('olaylar')?.scrollIntoView(), 0)
            }}
          />
          {count > 0 ? <Badge label={String(count)} /> : null}
          <Center xstyle={styles.avatar}>
            <Text type="inherit" weight="bold">
              {dash.userInitials}
            </Text>
          </Center>
        </HStack>
      }
    />
  )
}

export function DashboardLayout() {
  useOpsHub()
  return (
    <AppShell topNav={<TopBar />} sideNav={<Navigation />} contentPadding={5} variant="surface">
      <Outlet />
    </AppShell>
  )
}
