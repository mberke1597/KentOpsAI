import { Route, Routes } from 'react-router'
import { IncidentsPage } from './pages/IncidentsPage'

// "/" shows the page with nothing selected; "/incidents/:id" selects an incident.
function App() {
  return (
    <Routes>
      <Route path="/" element={<IncidentsPage />} />
      <Route path="/incidents/:id" element={<IncidentsPage />} />
    </Routes>
  )
}

export default App
