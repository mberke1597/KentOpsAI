import { Navigate, Route, Routes } from 'react-router'
import { DashboardLayout } from './layout/dashboard-layout'
import { AppPage } from './pages/app-page'
import { IncidentsPage } from './pages/IncidentsPage'
import { OverviewPage } from './pages/overview-page'

// Executive dashboard under the layout ("/" overview, "/uygulama/:id" per-app tab).
// The operator incidents page (Phase 2) keeps its own shell at "/incidents".
function App() {
  return (
    <Routes>
      <Route element={<DashboardLayout />}>
        <Route path="/" element={<OverviewPage />} />
        <Route path="/uygulama/:id" element={<AppPage />} />
      </Route>
      <Route path="/incidents" element={<IncidentsPage />} />
      <Route path="/incidents/:id" element={<IncidentsPage />} />
      <Route path="*" element={<Navigate to="/" replace />} />
    </Routes>
  )
}

export default App
