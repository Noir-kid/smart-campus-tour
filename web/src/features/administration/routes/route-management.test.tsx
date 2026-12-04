import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { MemoryRouter, Route, Routes } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { strToU8, zipSync } from 'fflate'
import StaffManageRouteCatalogPage from '../../../routes/staff/manage/StaffManageRouteCatalogPage'
import StaffManageRouteDetailsPage from '../../../routes/staff/manage/StaffManageRouteDetailsPage'
import StaffManageRouteFormPage from '../../../routes/staff/manage/StaffManageRouteFormPage'
import { versionedRoutesApi } from './versioned-api'
import { useAuthStore } from '../../../stores/auth-store'
import { useToastStore } from '../../../components/ui/toast-store'

// jsdom has no canvas; the package itself still goes through the real reader.
vi.mock('../../administration/pois/map/versioned-package', async importActual => ({
  ...await importActual<typeof import('../../administration/pois/map/versioned-package')>(),
  rasterPngBlob: vi.fn(async () => new Blob(['png'], { type: 'image/png' })),
}))
/** 4x4 cells of 0.5 m from (10, 20), every cell occupied, so any newly written pose lacks clearance. */
const occupiedPackage = () => zipSync({
  'map.yaml': strToU8('image: map.pgm\nmode: trinary\nresolution: 0.5\norigin: [10, 20, 0]\nnegate: 0\noccupied_thresh: 0.65\nfree_thresh: 0.25\n'),
  'map.pgm': strToU8(`P2\n4 4\n255\n${Array(16).fill(0).join(' ')}\n`),
})

const map = { id: 'map-v1', areaKey: 'library', areaName: 'Library', versionNumber: 1, mapKey: 'library-v1', packageFileName: 'library.zip', packageSha256: 'a'.repeat(64), imageFileName: 'map.pgm', imageWidth: 2, imageHeight: 2, resolution: 0.5, originX: 10, originY: 20, originYaw: 0, negate: false, occupiedThreshold: 0.65, freeThreshold: 0.25, frameId: 'map', validationStatus: 'VALID', uploadedAt: '2026-10-27T10:00:00Z' }
// ADR-0060: a route takes a POI only with an approved narration, so every passed fixture POI carries one.
const approvedNarration = { approved: { revisionNumber: 1, approvedByUserId: 'staff-2', approvedByName: 'Lan', approvedAt: '2026-11-15T02:00:00Z' }, draft: null }
const withApprovedNarration = <T extends { revision: { navigationStatus: string } }>(items: T[]) =>
  items.map(item => item.revision.navigationStatus === 'PASS' ? { ...item, narration: approvedNarration } : item)
const proposals = withApprovedNarration([
  { id: 'p-pass', currentRevision: 2, rowVersion: 'AQIDBAUGBwg=', revision: { id: 'poi-rev-pass', revisionNumber: 2, mapVersionId: 'map-v1', mapKey: 'library-v1', name: 'Verified entrance', purpose: 'Entry', description: null, x: 10.2, y: 20.4, yaw: 0, cameraPreset: 'FRONT', isSubmitted: true, submittedAt: '2026-10-27T10:00:00Z', navigationStatus: 'PASS', verificationSourceRevisionId: 'poi-rev-pass' } },
  { id: 'p-hall', currentRevision: 1, rowVersion: 'AQIDBAUGBwg=', revision: { id: 'poi-rev-hall', revisionNumber: 1, mapVersionId: 'map-v1', mapKey: 'library-v1', name: 'Verified hall', purpose: 'Hall', description: null, x: 11.4, y: 20.4, yaw: 0, cameraPreset: 'FRONT', isSubmitted: true, submittedAt: '2026-10-27T10:00:00Z', navigationStatus: 'PASS', verificationSourceRevisionId: 'poi-rev-hall' } },
  { id: 'p-parking', currentRevision: 1, rowVersion: 'AQIDBAUGBwg=', revision: { id: 'poi-rev-parking', revisionNumber: 1, mapVersionId: 'map-v1', mapKey: 'library-v1', name: 'Parking', purpose: 'Parking', description: null, x: 10.2, y: 21.6, yaw: 0, cameraPreset: 'FRONT', isSubmitted: true, submittedAt: '2026-10-27T10:00:00Z', navigationStatus: 'PASS', verificationSourceRevisionId: 'poi-rev-parking' } },
  { id: 'p-pending', currentRevision: 1, rowVersion: 'AQIDBAUGBwg=', revision: { id: 'poi-rev-pending', revisionNumber: 1, mapVersionId: 'map-v1', mapKey: 'library-v1', name: 'Pending POI', purpose: 'Pending', description: null, x: 1, y: 1, yaw: 0, cameraPreset: 'FRONT', isSubmitted: true, submittedAt: '2026-10-27T10:00:00Z', navigationStatus: 'NOT_CHECKED', verificationSourceRevisionId: null } },
  { id: 'p-other-map', currentRevision: 1, rowVersion: 'AQIDBAUGBwg=', revision: { id: 'poi-rev-other', revisionNumber: 1, mapVersionId: 'map-v2', mapKey: 'library-v2', name: 'Other map POI', purpose: 'Other', description: null, x: 2, y: 2, yaw: 0, cameraPreset: 'FRONT', isSubmitted: true, submittedAt: '2026-10-27T10:00:00Z', navigationStatus: 'PASS', verificationSourceRevisionId: 'poi-rev-other' } },
])
const route = { routeId: 'route-1', revisionId: 'route-rev-1', revisionNumber: 1, name: 'Library tour', description: null, isActive: true, mapVersionId: 'map-v1', mapKey: 'library-v1', mapPackageSha256: 'a'.repeat(64), startX: 11.4, startY: 21.6, startYaw: 0, endMode: 'LAST_POI', endX: null, endY: null, endYaw: null, configurationFingerprint: 'c'.repeat(64), isSubmitted: false, verificationStatus: 'NOT_CHECKED', effectiveTestRunId: null as string | null, durationStatus: 'INCOMPLETE_CONTENT_AUDIO_DATA', dwellDurationSeconds: 60, stops: [{ poiRevisionId: 'poi-rev-pass', sourcePoiVerificationRecordId: 'verify-1', stopOrder: 1, dwellSeconds: 30, headSteps: [{ preset: 'FRONT', holdSeconds: 10 }], name: 'Verified entrance', x: 10.2, y: 20.4, yaw: 0, cameraPreset: 'FRONT' }, { poiRevisionId: 'poi-rev-hall', sourcePoiVerificationRecordId: 'verify-2', stopOrder: 2, dwellSeconds: 30, headSteps: [{ preset: 'FRONT', holdSeconds: 10 }], name: 'Verified hall', x: 11.4, y: 20.4, yaw: 0, cameraPreset: 'FRONT' }], testRuns: [] as unknown[], revisionHistory: [{ revisionId: 'route-rev-1', revisionNumber: 1, mapVersionId: 'map-v1', mapPackageSha256: 'a'.repeat(64), configurationFingerprint: 'c'.repeat(64), isSubmitted: false, verificationStatus: 'NOT_CHECKED', effectiveTestRunId: null, createdAt: '2026-10-27T10:00:00Z' }], eligibilityIssues: ['INCOMPLETE_CONTENT_AUDIO_DATA'] }
const response = (data: unknown, status = 200) => new Response(JSON.stringify({ success: status < 400, message: 'OK', data, pagination: { page: 1, pageSize: 100, totalItems: 0, totalPages: 0 }, errors: null }), { status, headers: { 'Content-Type': 'application/json' } })
let requests: Array<{ url: URL; init?: RequestInit }> = []
let submissionFailure: 409 | 500 | null = null
let mapEligible = true
let extraProposals: unknown[] = []
// POIs only a map-filtered request returns, as when the unfiltered list stops at its 100 most recently updated POIs.
let mapOnlyProposals: unknown[] = []
let submissionFailureBody: unknown = null
let currentRoute = structuredClone(route)
let scheduledTours: unknown[] = []
let clearanceMeters: number | undefined
let createFailure: Response | null = null
// GET .../tours/shifts for the review step's estimate; null data until a test sets it.
let tourShifts: unknown = null
// The map-v1 robot (ADR-0066 readiness); none by default.
let mapRobot: unknown = undefined

function renderAt(path: string, client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })) {
  return render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}><Routes>
    <Route path="/staff/manage/routes" element={<StaffManageRouteCatalogPage />} />
    <Route path="/staff/manage/routes/new" element={<StaffManageRouteFormPage />} />
    <Route path="/staff/manage/routes/:routeId" element={<StaffManageRouteDetailsPage />} />
    <Route path="/staff/manage/routes/:routeId/edit" element={<StaffManageRouteFormPage />} />
  </Routes></MemoryRouter></QueryClientProvider>)
}

const next = () => fireEvent.click(screen.getByRole('button', { name: /^Tiếp/ }))
// The pose picker needs the raster, which these tests do not serve; copying a POI's pose is the same draft change.
const startFromPoi = (poiRevisionId: string) => fireEvent.change(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByLabelText('POI làm điểm bắt đầu'), { target: { value: poiRevisionId } })

describe('Staff versioned Route workflow', () => {
  beforeEach(() => {
    requests = []
    submissionFailure = null
    mapEligible = true
    extraProposals = []
    mapOnlyProposals = []
    submissionFailureBody = null
    currentRoute = structuredClone(route)
    clearanceMeters = undefined
    createFailure = null
    scheduledTours = []
    tourShifts = null
    mapRobot = undefined
    useAuthStore.setState({ isAuthReady: true, isAuthenticated: true, accessToken: 'staff-token', user: { userId: 'staff-1', username: 'staff', role: 'Staff' } })
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost'); requests.push({ url, init })
      if (url.pathname === '/api/maps/versions') return response([{ map: { ...map, id: 'map-empty', mapKey: 'map-without-poi', versionNumber: 3 }, latestDeployment: null, canUseForPoiPreparation: true }, { map, latestDeployment: null, canUseForPoiPreparation: mapEligible, runningRobot: mapRobot, poiClearanceMeters: clearanceMeters, routeMinStops: 2, routeMinStopSeparationMeters: 1, currentlyDeployedOn: [] }])
      if (url.pathname === '/api/maps/versions/map-v1/package') return new Response(occupiedPackage())
      if (url.pathname === '/api/staff/poi-proposals') {
        const mapId = url.searchParams.get('mapVersionId')
        const listed = [...proposals, ...extraProposals]
        return response(mapId ? ([...listed, ...mapOnlyProposals] as Array<{ revision: { mapVersionId: string } }>).filter(item => item.revision.mapVersionId === mapId) : listed)
      }
      if (url.pathname === '/api/routes' && init?.method !== 'POST') return response([currentRoute])
      if (url.pathname === '/api/staff/routes' && init?.method === 'POST') return createFailure ?? response(route)
      if (url.pathname === '/api/routes/route-1/revisions') return response(currentRoute)
      if (url.pathname === '/api/staff/routes/route-1/revisions' && init?.method === 'POST')
        return response({ ...currentRoute, ...JSON.parse(String(init.body)), revisionId: 'route-rev-2', revisionNumber: currentRoute.revisionNumber + 1 })
      if (url.pathname === '/api/staff/routes/route-1/scheduled-tours') return response(scheduledTours)
      if (url.pathname === '/api/staff/manage/tours/shifts') return response(tourShifts)
      if (url.pathname === '/api/staff/routes/route-1/revisions/route-rev-1/submit') {
        await new Promise(resolve => setTimeout(resolve, 40))
        if (submissionFailure) return new Response(JSON.stringify(submissionFailureBody ?? { message: submissionFailure === 409 ? 'Revision đã cũ.' : 'Lỗi máy chủ.' }), { status: submissionFailure })
        currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'NOT_TESTED', revisionHistory: currentRoute.revisionHistory.map(item => ({ ...item, isSubmitted: true })) }
        return response(currentRoute)
      }
      return response(null)
    }))
  })
  afterEach(() => { vi.unstubAllGlobals(); useAuthStore.getState().logout() })

  const fillNewRoute = async () => {
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
    next()
    startFromPoi('poi-rev-parking')
    next()
  }

  it('opens a draft on the newest map of the same area and clears old-map stops and poses before saving', async () => {
    extraProposals = [{ ...proposals[0], id: 'p-new-map', revision: { ...proposals[0].revision,
      id: 'poi-new-map', mapVersionId: 'map-empty', name: 'New map entrance' } }]
    renderAt('/staff/manage/routes/route-1')
    const update = await screen.findByRole('link', { name: 'Cập nhật map mới nhất' })
    expect(update).toHaveAttribute('href', '/staff/manage/routes/route-1/edit?mapVersionId=map-empty')
    fireEvent.click(update)
    expect(await screen.findByLabelText('Bản đồ')).toHaveValue('map-empty')
    expect(screen.getByLabelText('Tên tuyến')).toHaveValue(route.name)
    expect(screen.getByText(/Đang cập nhật sang map mới nhất/)).toBeInTheDocument()
    next()
    expect(screen.getByRole('checkbox', { name: /New map entrance/ })).not.toBeChecked()
    expect(screen.queryByRole('checkbox', { name: /Verified entrance/ })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByText('Chưa chọn')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(screen.getByRole('button', { name: 'Lưu nháp' })).toBeDisabled()
    expect(requests.filter(request => request.init?.method === 'POST')).toHaveLength(0)
  })

  it('checks the newest map by its own POIs, not only the capped list of recently updated POIs', async () => {
    mapOnlyProposals = [{ ...proposals[0], id: 'p-new-map', revision: { ...proposals[0].revision,
      id: 'poi-new-map', mapVersionId: 'map-empty', name: 'New map entrance' } }]
    renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('link', { name: 'Cập nhật map mới nhất' }))
    expect(await screen.findByLabelText('Bản đồ')).toHaveValue('map-empty')
    expect(requests.some(request => request.url.pathname === '/api/staff/poi-proposals' && request.url.searchParams.get('mapVersionId') === 'map-empty')).toBe(true)
    next()
    expect(screen.getByRole('checkbox', { name: /New map entrance/ })).not.toBeChecked()
  })

  it('explains why the latest map cannot be used instead of silently choosing an older map', async () => {
    renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByRole('button', { name: 'Cập nhật map mới nhất' })).toBeDisabled()
    expect(await screen.findByText('Map mới nhất chưa có POI đạt kiểm chứng và có thuyết minh đã duyệt.')).toBeInTheDocument()
  })

  it('never switches to another area or a retired newer map', async () => {
    const fetchBefore = vi.mocked(fetch).getMockImplementation()!
    vi.mocked(fetch).mockImplementation((input, init) => {
      const url = new URL(String(input), 'http://localhost')
      if (url.pathname === '/api/maps/versions') return Promise.resolve(response([
        { map, canUseForPoiPreparation: true },
        { map: { ...map, id: 'map-other', areaKey: 'other-area', versionNumber: 99 }, canUseForPoiPreparation: true },
        { map: { ...map, id: 'map-retired', versionNumber: 10, status: 'RETIRED' }, canUseForPoiPreparation: true },
      ]))
      return fetchBefore(input, init)
    })
    renderAt('/staff/manage/routes/route-1/edit?mapVersionId=map-other')
    expect(await screen.findByLabelText('Bản đồ')).toHaveValue('map-v1')
    fireEvent.click(screen.getByRole('button', { name: /Bước 2/ }))
    expect(screen.getByRole('checkbox', { name: /Verified entrance/ })).toBeChecked()
  })

  it('offers cancel, save draft, and save-and-submit on the review step, like the POI form', async () => {
    await fillNewRoute()
    expect(screen.getByRole('link', { name: 'Hủy bỏ' })).toHaveAttribute('href', '/staff/manage/routes')
    fireEvent.click(screen.getByRole('button', { name: 'Lưu và gửi chạy thử' }))
    expect(await screen.findByRole('heading', { name: 'Library tour' })).toBeInTheDocument()
    const order = requests.filter(r => r.init?.method === 'POST').map(r => r.url.pathname)
    expect(order).toEqual(['/api/staff/routes', '/api/staff/routes/route-1/revisions/route-rev-1/submit'])
    expect(useToastStore.getState().toasts.at(-1)).toMatchObject({ title: 'Đã tạo tuyến “Library tour”', detail: expect.stringMatching(/Đã gửi chạy thử, chờ Kỹ thuật chạy thử/) })
  })

  it('keeps the saved draft and says so when the submit after saving is refused', async () => {
    submissionFailure = 409
    await fillNewRoute()
    fireEvent.click(screen.getByRole('button', { name: 'Lưu và gửi chạy thử' }))
    expect(await screen.findByRole('heading', { name: 'Library tour' })).toBeInTheDocument()
    expect(useToastStore.getState().toasts.at(-1)).toMatchObject({ tone: 'error', title: 'Đã lưu “Library tour” nhưng chưa gửi được chạy thử' })
    expect(screen.getByRole('button', { name: 'Gửi chạy thử' })).toBeInTheDocument()
  })

  it('selects only PASS POI revisions for the chosen map and creates/submits the exact route revision', async () => {
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    expect(await screen.findByText('Verified entrance')).toBeInTheDocument()
    expect(screen.queryByText('Pending POI')).not.toBeInTheDocument()
    expect(screen.queryByText('Other map POI')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified entrance/ }))
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
    next()
    startFromPoi('poi-rev-parking')
    next()
    fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
    expect(await screen.findByRole('heading', { name: 'Library tour' })).toBeInTheDocument()
    expect(requests.filter(r => r.url.pathname === '/api/staff/routes' && r.init?.method === 'POST')).toHaveLength(1)
    const create = requests.find(r => r.url.pathname === '/api/staff/routes' && r.init?.method === 'POST')!
    const createBody = JSON.parse(String(create.init?.body))
    expect(createBody).toMatchObject({ mapVersionId: 'map-v1', expectedCurrentRevision: 0, startX: 10.2, startY: 21.6, startYaw: 0, endMode: 'LAST_POI', stops: [{ poiRevisionId: 'poi-rev-pass', dwellSeconds: 30 }, { poiRevisionId: 'poi-rev-hall', dwellSeconds: 30 }] })
    expect(createBody.requestId).toBeTruthy()
    expect(requests.some(r => r.url.pathname === '/api/technical/poi-verifications')).toBe(false)
    // One notice per state: the draft says what Staff does next, with no second warning beside it.
    expect(screen.getByText(/^Bản này chưa gửi chạy thử. Staff kiểm tra lại các điểm dừng/)).toBeInTheDocument()
    expect(screen.queryByText(/Chưa tạo được Tour/)).not.toBeInTheDocument()
    expect(screen.queryByText('NOT_TESTED')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Gửi chạy thử' }))
    await waitFor(() => expect(requests.some(r => r.url.pathname === '/api/staff/routes/route-1/revisions/route-rev-1/submit')).toBe(true))
    const submit = requests.find(r => r.url.pathname.endsWith('/submit'))!
    expect(JSON.parse(String(submit.init?.body))).toMatchObject({ expectedCurrentRevision: 1 })
  })

  // Choice for ADR-0060: an unapproved POI stays in the list with its narration state but cannot be ticked,
  // the same way a map without a passed POI stays visible but disabled.
  it('shows each passed POI’s narration state and does not let Staff tick one without approved narration', async () => {
    extraProposals = [
      { ...proposals[2], id: 'p-draft', revision: { ...proposals[2].revision, id: 'poi-rev-draft', name: 'Draft narration POI', x: 12, y: 21 }, narration: { approved: null, draft: { revisionNumber: 1, lastEditedByUserId: 'staff-1', lastEditedByName: 'An', lastEditedAt: '2026-11-15T02:00:00Z', rowVersion: 'n1' } } },
      { ...proposals[2], id: 'p-none', revision: { ...proposals[2].revision, id: 'poi-rev-none', name: 'No narration POI', x: 12, y: 22 }, narration: null },
    ]
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    expect(await screen.findByRole('checkbox', { name: /Verified entrance/ })).toBeEnabled()
    expect(screen.getByRole('checkbox', { name: /Verified entrance/ })).not.toHaveAccessibleDescription()
    expect(screen.getAllByText('Thuyết minh: Đã duyệt')).toHaveLength(3)
    const draft = screen.getByRole('checkbox', { name: /Draft narration POI/ })
    expect(draft).toBeDisabled()
    expect(draft).toHaveAccessibleDescription('Thuyết minh chờ duyệt, chưa chọn được')
    expect(screen.getByRole('checkbox', { name: /No narration POI/ })).toHaveAccessibleDescription('Chưa có thuyết minh, chưa chọn được')
  })

  it('names a kept stop whose narration is not approved before Save and lets Staff untick it', async () => {
    const hall = proposals.find(item => item.id === 'p-hall')!
    const proposalsWithoutApproval = [{ ...hall, narration: null }]
    extraProposals = proposalsWithoutApproval
    // The edited revision keeps poi-rev-hall; the extra copy without approval wins the lookup for that revision.
    vi.mocked(fetch).mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost'); requests.push({ url, init })
      if (url.pathname === '/api/maps/versions') return response([{ map, latestDeployment: null, canUseForPoiPreparation: true, routeMinStops: 1, routeMinStopSeparationMeters: 1, currentlyDeployedOn: [] }])
      if (url.pathname === '/api/staff/poi-proposals') return response([proposals[0], ...proposalsWithoutApproval])
      if (url.pathname === '/api/routes/route-1/revisions') return response(currentRoute)
      if (url.pathname === '/api/routes') return response([currentRoute])
      return response(null)
    })
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Điểm dừng/ }))
    const hallBox = await screen.findByRole('checkbox', { name: /Verified hall/ })
    expect(hallBox).toBeChecked()
    expect(hallBox).toBeEnabled()
    expect(screen.getByText(/bỏ chọn Verified hall hoặc duyệt thuyết minh trước/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    fireEvent.click(hallBox)
    expect(screen.queryByText(/bỏ chọn Verified hall/)).not.toBeInTheDocument()
  })

  it('explains a save refused with POI_NARRATION_NOT_APPROVED in Vietnamese', async () => {
    createFailure = new Response(JSON.stringify({ success: false, message: 'POI Verified hall chưa có thuyết minh đã duyệt.', data: null, errors: { code: 'POI_NARRATION_NOT_APPROVED' } }), { status: 409, headers: { 'Content-Type': 'application/json' } })
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
    next()
    startFromPoi('poi-rev-parking')
    next()
    fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
    expect(await screen.findByText('POI Verified hall chưa có thuyết minh đã duyệt. Nhờ một Staff khác duyệt thuyết minh ở trang POI, hoặc bỏ điểm đó ở bước 2, rồi lưu lại.')).toBeInTheDocument()
  })

  // ADR-0062: a retired POI is never offered for a new stop; a kept stop on one says so and can be removed.
  describe('a retired POI', () => {
    it('is not offered as a stop', async () => {
      extraProposals = [{ ...proposals[2], id: 'p-retired', retiredAt: '2026-11-15T05:00:00Z', canReactivate: true,
        revision: { ...proposals[2].revision, id: 'poi-rev-retired', name: 'Retired POI', x: 12, y: 21 } }]
      renderAt('/staff/manage/routes/new')
      fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
      fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
      next()
      expect(await screen.findByRole('checkbox', { name: /Verified entrance/ })).toBeInTheDocument()
      expect(screen.queryByText('Retired POI')).not.toBeInTheDocument()
    })

    it('names a kept stop on it, blocks Next, and removes the stop on request', async () => {
      const hall = proposals.find(item => item.id === 'p-hall')!
      const retiredHall = { ...hall, retiredAt: '2026-11-15T05:00:00Z', canReactivate: true }
      vi.mocked(fetch).mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = new URL(String(input), 'http://localhost'); requests.push({ url, init })
        if (url.pathname === '/api/maps/versions') return response([{ map, latestDeployment: null, canUseForPoiPreparation: true, routeMinStops: 1, routeMinStopSeparationMeters: 1, currentlyDeployedOn: [] }])
        if (url.pathname === '/api/staff/poi-proposals') return response([proposals[0], retiredHall])
        if (url.pathname === '/api/routes/route-1/revisions') return response(currentRoute)
        if (url.pathname === '/api/routes') return response([currentRoute])
        return response(null)
      })
      renderAt('/staff/manage/routes/route-1/edit')
      await screen.findByLabelText('Tên tuyến')
      fireEvent.click(screen.getByRole('button', { name: /Điểm dừng/ }))
      const hallBox = await screen.findByRole('checkbox', { name: /Verified hall/ })
      expect(hallBox).toBeChecked()
      const notice = screen.getByText('POI này đã ngưng dùng. Bỏ điểm dừng này, hoặc dùng lại POI ở trang POI, rồi lưu tuyến.')
      expect(screen.getByText(/bỏ điểm dừng Verified hall \(POI đã ngưng dùng\)/)).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
      fireEvent.click(within(notice.parentElement!).getByRole('button', { name: 'Bỏ điểm dừng' }))
      expect(screen.queryByText(/POI này đã ngưng dùng/)).not.toBeInTheDocument()
      // The retired POI is not offered again once its stop is gone.
      expect(screen.queryByRole('checkbox', { name: /Verified hall/ })).not.toBeInTheDocument()
    })

    it('explains POI_RETIRED from the server in Vietnamese', async () => {
      createFailure = new Response(JSON.stringify({ success: false, message: 'POI Verified hall đã ngưng dùng. Bỏ khỏi tuyến hoặc dùng lại POI.', data: null, errors: { code: 'POI_RETIRED' } }), { status: 409, headers: { 'Content-Type': 'application/json' } })
      renderAt('/staff/manage/routes/new')
      fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
      fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
      next()
      fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
      fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
      next()
      startFromPoi('poi-rev-parking')
      next()
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      expect(await screen.findByText('POI Verified hall đã ngưng dùng. Bỏ khỏi tuyến hoặc dùng lại POI.')).toBeInTheDocument()
    })
  })

  // ADR-0061: a stop keeps the exact POI revision it was saved with. Before this change a stop on an older revision
  // vanished from the list, its name fell back to its GUID, and ticking the POI added a second revision of it.
  describe('a stop on an older revision of its POI', () => {
    const oldStop = (poiRevisionId: string, poiProposalId: string, name: string, x: number) =>
      ({ ...route.stops[0], poiRevisionId, poiProposalId, name, x, y: 20.4, yaw: 0, cameraPreset: 'FRONT' })
    const editStops = async () => {
      renderAt('/staff/manage/routes/route-1/edit')
      await screen.findByLabelText('Tên tuyến')
      fireEvent.click(screen.getByRole('button', { name: /Điểm dừng/ }))
      return screen.findByRole('region', { name: 'Điểm dừng' })
    }

    it('keeps its saved name and offers the newer passed revision, saying a moved POI needs a new test run', async () => {
      currentRoute = { ...route, stops: [oldStop('poi-rev-pass-old', 'p-pass', 'Old entrance', 9.8), route.stops[1]] } as typeof route
      const step = within(await editStops())
      const box = step.getByRole('checkbox', { name: /Old entrance/ })
      expect(box).toBeChecked()
      expect(step.queryByText(/poi-rev-pass-old/)).not.toBeInTheDocument()
      // The newer revision of the same POI is not offered as a second stop.
      expect(step.queryByRole('checkbox', { name: /Verified entrance/ })).not.toBeInTheDocument()
      const row = within(box.closest('li')!)
      expect(row.getByText('POI này có phiên bản mới đã đạt. Tuyến sẽ phải chạy thử lại.')).toBeInTheDocument()
      fireEvent.change(row.getByLabelText('Thời gian dừng Old entrance (giây)'), { target: { value: '45' } })
      fireEvent.click(row.getByRole('button', { name: 'Dùng bản mới' }))
      expect(step.getByRole('checkbox', { name: /Verified entrance/ })).toBeChecked()
      expect(step.queryByRole('checkbox', { name: /Old entrance/ })).not.toBeInTheDocument()

      fireEvent.click(screen.getByRole('button', { name: /Xem lại và lưu/ }))
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      await waitFor(() => expect(requests.some(r => r.url.pathname === '/api/staff/routes/route-1/revisions' && r.init?.method === 'POST')).toBe(true))
      const body = JSON.parse(String(requests.find(r => r.url.pathname === '/api/staff/routes/route-1/revisions' && r.init?.method === 'POST')!.init?.body))
      expect(body.stops[0]).toEqual({ poiRevisionId: 'poi-rev-pass', dwellSeconds: 45, headSteps: [{ preset: 'FRONT', holdSeconds: 10 }] })
      expect(body.stops).toHaveLength(2)
    })

    it('does not ask for a new test run when the newer revision kept the pose and camera', async () => {
      currentRoute = { ...route, stops: [oldStop('poi-rev-pass-old', 'p-pass', 'Old entrance', 10.2), route.stops[1]] } as typeof route
      const row = within((await within(await editStops()).findByRole('checkbox', { name: /Old entrance/ })).closest('li')!)
      expect(row.getByText('POI này có phiên bản mới đã đạt.')).toBeInTheDocument()
      expect(row.getByRole('button', { name: 'Dùng bản mới' })).toBeInTheDocument()
    })

    it('keeps the old revision without an offer while the newer one has not passed', async () => {
      currentRoute = { ...route, stops: [route.stops[0], oldStop('poi-rev-pending-old', 'p-pending', 'Old pending', 11.4)] } as typeof route
      const step = within(await editStops())
      const row = within(step.getByRole('checkbox', { name: /Old pending/ }).closest('li')!)
      expect(row.getByText('POI này đang có bản sửa chưa đạt, tuyến giữ bản cũ.')).toBeInTheDocument()
      expect(row.queryByRole('button', { name: 'Dùng bản mới' })).not.toBeInTheDocument()
      expect(step.queryByText(/poi-rev-pending-old/)).not.toBeInTheDocument()
    })

    const updateNotice = async () => within((await screen.findByText(/Có POI trong tuyến vừa được cập nhật/)).closest('[role="alert"]') as HTMLElement)

    it('names the stops whose POI has a newer passed revision on the current route revision, apart by whether the robot pose moved', async () => {
      currentRoute = { ...route, stops: [oldStop('poi-rev-pass-old', 'p-pass', 'Old entrance', 9.8), oldStop('poi-rev-hall-old', 'p-hall', 'Old hall', 11.4), oldStop('poi-rev-pending-old', 'p-pending', 'Old pending', 12)] } as typeof route
      renderAt('/staff/manage/routes/route-1')
      const notice = await updateNotice()
      expect(notice.getByText('Old entrance: có phiên bản mới đã đạt, đã đổi vị trí, hướng hoặc camera. Chọn Dùng bản mới thì tuyến phải chạy thử lại.')).toBeInTheDocument()
      expect(notice.getByText('Old hall: có phiên bản mới đã đạt, vị trí, hướng và camera giữ nguyên. Chọn Dùng bản mới không cần chạy thử lại.')).toBeInTheDocument()
      expect(notice.queryByText(/Old pending/)).not.toBeInTheDocument()
      expect(notice.queryByText(/thuyết minh/)).not.toBeInTheDocument()
      expect(notice.queryByRole('link', { name: 'Sửa tuyến' })).not.toBeInTheDocument()
    })

    it('lists only the moved stops when every newer revision changed the robot pose', async () => {
      currentRoute = { ...route, stops: [oldStop('poi-rev-pass-old', 'p-pass', 'Old entrance', 9.8), route.stops[1]] } as typeof route
      renderAt('/staff/manage/routes/route-1')
      const notice = await updateNotice()
      expect(notice.getByText(/^Old entrance: có phiên bản mới đã đạt, đã đổi vị trí/)).toBeInTheDocument()
      expect(notice.queryByText(/giữ nguyên/)).not.toBeInTheDocument()
    })

    it('names the stops whose POI has newer approved narration than the route saved, without a new test run', async () => {
      currentRoute = { ...route, stops: [{ ...route.stops[0], newerNarrationRevisionNumber: 2 }, { ...route.stops[1], newerNarrationRevisionNumber: null }] } as unknown as typeof route
      renderAt('/staff/manage/routes/route-1')
      const notice = await updateNotice()
      expect(notice.getByText('Verified entrance: có lời thuyết minh mới đã duyệt. Lưu lại tuyến để dùng lời mới, không cần chạy thử lại.')).toBeInTheDocument()
      expect(notice.queryByText(/Verified hall/)).not.toBeInTheDocument()
      expect(notice.queryByText(/phiên bản mới đã đạt/)).not.toBeInTheDocument()
    })

    it('says nothing when every stop has the narration and POI revision in use', async () => {
      currentRoute = { ...route, stops: route.stops.map(stop => ({ ...stop, newerNarrationRevisionNumber: null })) } as typeof route
      renderAt('/staff/manage/routes/route-1')
      expect((await screen.findAllByText('Verified hall')).length).toBeGreaterThan(0)
      expect(screen.queryByText(/Có POI trong tuyến vừa được cập nhật/)).not.toBeInTheDocument()
    })

    it('says nothing about newer POI revisions on an older, read-only route revision', async () => {
      currentRoute = { ...route, stops: [oldStop('poi-rev-pass-old', 'p-pass', 'Old entrance', 9.8), route.stops[1]],
        revisionHistory: [...route.revisionHistory, { ...route.revisionHistory[0], revisionId: 'route-rev-2', revisionNumber: 2 }] } as typeof route
      renderAt('/staff/manage/routes/route-1?revisionId=route-rev-1')
      expect(await screen.findByText(/chỉ xem được/)).toBeInTheDocument()
      expect(screen.queryByText(/Có POI trong tuyến vừa được cập nhật/)).not.toBeInTheDocument()
    })

    it('explains ROUTE_DUPLICATE_POI in Vietnamese', async () => {
      createFailure = new Response(JSON.stringify({ success: false, message: 'POI Verified hall đã có trong tuyến. Mỗi POI chỉ được dùng một lần.', data: null, errors: { code: 'ROUTE_DUPLICATE_POI' } }), { status: 409, headers: { 'Content-Type': 'application/json' } })
      renderAt('/staff/manage/routes/new')
      fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour' } })
      fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
      next()
      fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
      fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
      next()
      startFromPoi('poi-rev-parking')
      next()
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      expect(await screen.findByText('POI Verified hall đã có trong tuyến. Mỗi POI chỉ được dùng một lần. Bỏ một trong hai điểm dừng ở bước 2 rồi lưu lại.')).toBeInTheDocument()
    })
  })

  it('only offers maps that already have a passed POI', async () => {
    renderAt('/staff/manage/routes/new')
    const select = await screen.findByLabelText('Bản đồ')
    expect(within(select).getByRole('option', { name: /Library · library-v1/ })).toBeEnabled()
    const otherMap = within(select).getByRole('option', { name: /Library · map-without-poi/ })
    expect(otherMap).toBeDisabled()
    expect(otherMap).toHaveTextContent('chưa có POI đạt')
  })

  it('blocks a map that lost its passing technical check even when its POIs passed', async () => {
    mapEligible = false
    renderAt('/staff/manage/routes/new')
    const select = await screen.findByLabelText('Bản đồ')
    const option = within(select).getByRole('option', { name: /Library · library-v1/ })
    expect(option).toBeDisabled()
    expect(option).toHaveTextContent('chưa đạt kiểm tra kỹ thuật')
    fireEvent.change(select, { target: { value: 'map-v1' } })
    expect(await screen.findByText(/không lưu được tuyến/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    expect(screen.getByText(/chọn bản đồ còn đạt kiểm tra kỹ thuật/)).toBeInTheDocument()
  })

  // C1: the shared Staff map note. No ready robot is said, but the map stays selectable and in its place.
  it('says a usable map has no ready robot without locking it or moving it', async () => {
    renderAt('/staff/manage/routes/new')
    const select = await screen.findByLabelText('Bản đồ')
    const option = within(select).getByRole('option', { name: /Library · library-v1/ })
    expect(option).toBeEnabled()
    expect(option).toHaveTextContent('Library · library-v1 (chưa có robot sẵn sàng)')
    // A map blocked for a route reason keeps that reason alone, and the order is still usable maps first.
    expect(within(select).getAllByRole('option').map(item => item.textContent)).toEqual([
      '— Chọn bản đồ —', 'Library · library-v1 (chưa có robot sẵn sàng)', 'Library · map-without-poi (mới nhất, chưa có POI đạt)',
    ])
  })

  it('adds no robot note once a robot is ready on the map', async () => {
    mapRobot = { id: 'robot-1', robotCode: 'amr-01', displayName: 'AMR 01', readiness: { state: 'READY' } }
    renderAt('/staff/manage/routes/new')
    const option = within(await screen.findByLabelText('Bản đồ')).getByRole('option', { name: /Library · library-v1/ })
    expect(option).toHaveTextContent(/^Library · library-v1$/)
  })

  it('walks a new route step by step and says what is missing before each next step', async () => {
    renderAt('/staff/manage/routes/new')
    await screen.findByLabelText('Tên tuyến')
    expect(screen.getByRole('button', { name: /Bước 1/ })).toHaveAttribute('aria-current', 'step')
    expect(screen.getByRole('button', { name: /Bước 3/ })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    expect(screen.getByText('Cần: nhập tên tuyến, chọn bản đồ.')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Tên tuyến'), { target: { value: 'Steps' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    expect(screen.getByText('Cần: chọn ít nhất 2 điểm dừng.')).toBeInTheDocument()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
    // One stop is not a route: the minimum comes with the map version.
    expect(screen.getByText('Cần: chọn ít nhất 2 điểm dừng.')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Thời gian dừng Verified entrance (giây)'), { target: { value: '14' } })
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
    expect(screen.getByText('Cần: thời gian dừng từ 15 đến 300 giây.')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Thời gian dừng Verified entrance (giây)'), { target: { value: '301' } })
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    fireEvent.change(screen.getByLabelText('Thời gian dừng Verified entrance (giây)'), { target: { value: '300' } })
    next()
    // A new route has no start until one is placed; nothing defaults to 0, 0, 0.
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByText('Chưa chọn')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    // ADR-0065: the end is the last stop or the start; a separate end pose is no longer offered.
    expect(screen.queryByRole('radio', { name: /Về một vị trí riêng/ })).not.toBeInTheDocument()
    expect(screen.getByText('Cần: chọn POI làm điểm bắt đầu.')).toBeInTheDocument()
    startFromPoi('poi-rev-parking')
    // The copy select keeps naming the POI the start came from instead of falling back to its placeholder.
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByLabelText('POI làm điểm bắt đầu')).toHaveValue('poi-rev-parking')
    fireEvent.click(screen.getByRole('radio', { name: /Quay về điểm bắt đầu/ }))
    expect(screen.queryByRole('region', { name: 'Vị trí kết thúc' })).not.toBeInTheDocument()
    next()
    const review = within(screen.getByRole('region', { name: 'Xem lại và lưu' }))
    expect(review.getByText('x 10.20 m · y 21.60 m')).toBeInTheDocument()
    expect(review.getByText('Quay về điểm bắt đầu')).toBeInTheDocument()
    expect(review.getByLabelText('Lộ trình robot đi')).toHaveTextContent('Bắt đầu → 1. Verified entrance → 2. Verified hall → Kết thúc tại điểm bắt đầu')
    expect(review.getByText('5 phút 30 giây')).toBeInTheDocument()
    // Without the server's speed the estimate is not guessed.
    expect(await review.findByText('Chưa tính được thời lượng dự kiến. Hệ thống sẽ tính khi lưu.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Quay lại/ }))
    expect(screen.getByRole('button', { name: /Bước 3/ })).toHaveAttribute('aria-current', 'step')
  })

  it('shows the estimated narration length of each stop and warns while its dwell is shorter (ADR-0076)', async () => {
    // 301 characters at the default 10 characters per second: 31 seconds, longer than the default 30-second dwell.
    extraProposals = [{ ...proposals[1], id: 'p-long', revision: { ...proposals[1].revision, id: 'poi-rev-long', name: 'Long narration POI', x: 12.6 },
      narration: { ...approvedNarration, approved: { ...approvedNarration.approved, narrationCharacters: 301 } } }]
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Narration' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
    fireEvent.click(screen.getByRole('checkbox', { name: /Long narration POI/ }))
    // Ticking starts the stop at 31 + 15 seconds; a dwell Staff then shortens below the narration is warned about.
    expect(screen.getByLabelText('Thời gian dừng Long narration POI (giây)')).toHaveValue(46)
    fireEvent.change(screen.getByLabelText('Thời gian dừng Long narration POI (giây)'), { target: { value: '30' } })
    expect(screen.getByText(/Thuyết minh ước lượng 31 giây, dài hơn thời gian dừng 30 giây/)).toHaveAttribute('role', 'alert')
    // A POI whose summary carries no length (no text to read) gets no estimate and no warning.
    expect(screen.getAllByText(/Thuyết minh ước lượng/)).toHaveLength(1)
    // A warning, not a block: Staff may still go on, the READY check is the gate.
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
    fireEvent.change(screen.getByLabelText('Thời gian dừng Long narration POI (giây)'), { target: { value: '31' } })
    expect(screen.getByText('Thuyết minh ước lượng 31 giây.')).not.toHaveAttribute('role')
  })

  it('starts a ticked stop long enough for its approved narration and keeps a saved dwell as it is (ADR-0076 addendum)', async () => {
    // 450 characters at the default 10 characters per second: 45 seconds, so the stop starts at 45 + 15 = 60.
    const narrated = { ...approvedNarration, approved: { ...approvedNarration.approved, narrationCharacters: 450 } }
    extraProposals = [{ ...proposals[1], id: 'p-long', revision: { ...proposals[1].revision, id: 'poi-rev-long', name: 'Long narration POI', x: 12.6 }, narration: narrated }]
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Narration' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Long narration POI/ }))
    expect(screen.getByLabelText('Thời gian dừng Long narration POI (giây)')).toHaveValue(60)
    expect(screen.getByText('Thuyết minh ước lượng 45 giây.')).not.toHaveAttribute('role')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('starts a ticked stop with the 20-second voting margin when Viewers choose the next stop', async () => {
    const narrated = { ...approvedNarration, approved: { ...approvedNarration.approved, narrationCharacters: 450 } }
    extraProposals = [{ ...proposals[1], id: 'p-long', revision: { ...proposals[1].revision, id: 'poi-rev-long', name: 'Long narration POI', x: 12.6 }, narration: narrated }]
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Narration' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('switch'))
    fireEvent.click(await screen.findByRole('checkbox', { name: /Long narration POI/ }))
    expect(screen.getByLabelText('Thời gian dừng Long narration POI (giây)')).toHaveValue(65)
    // Turning voting off afterwards does not recompute a stop already on the route.
    fireEvent.click(screen.getByRole('switch'))
    expect(screen.getByLabelText('Thời gian dừng Long narration POI (giây)')).toHaveValue(65)
  })

  it('keeps a saved 30-second dwell when the route is opened for editing, even with a longer narration now approved', async () => {
    const narrated = { ...approvedNarration, approved: { ...approvedNarration.approved, narrationCharacters: 450 } }
    extraProposals = []
    const withNarration = proposals.map(item => item.id === 'p-pass' ? { ...item, narration: narrated } : item)
    vi.mocked(fetch).mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost'); requests.push({ url, init })
      if (url.pathname === '/api/maps/versions') return response([{ map, latestDeployment: null, canUseForPoiPreparation: true, routeMinStops: 2, routeMinStopSeparationMeters: 1, currentlyDeployedOn: [] }])
      if (url.pathname === '/api/staff/poi-proposals') return response(withNarration)
      if (url.pathname === '/api/routes') return response([currentRoute])
      if (url.pathname === '/api/routes/route-1/revisions') return response(currentRoute)
      return response(null)
    })
    renderAt('/staff/manage/routes/route-1/edit')
    fireEvent.click(await screen.findByRole('button', { name: /Bước 2/ }))
    expect(await screen.findByLabelText('Thời gian dừng Verified entrance (giây)')).toHaveValue(30)
    expect(screen.getByText(/Thuyết minh ước lượng 45 giây, dài hơn thời gian dừng 30 giây/)).toHaveAttribute('role', 'alert')
  })

  // D2: the review step estimates as the server will (dwell plus travel at its speed), not from dwell alone.
  it('shows the expected length with travel and warns about a shift the dwell alone would fit', async () => {
    const shift = { code: 'S9', name: 'Ca ngắn', startsAt: '2099-01-01T01:00:00Z', endsAt: '2099-01-01T01:31:00Z', tourStartsAt: '2099-01-01T01:15:00Z', time: '08:15', maxDurationSeconds: 60, block: null }
    tourShifts = { days: [{ date: '2099-01-01', shifts: [shift] }], recommendedMaxSeconds: 3600, quickTourWaitMinutes: 30, estimatedSpeedMetersPerSecond: 0.25 }
    await fillNewRoute()
    const review = within(screen.getByRole('region', { name: 'Xem lại và lưu' }))
    // Dwell 30 + 30 s (1 minute, fits Ca ngắn); parking -> entrance -> hall is 2.4 m = 10 s, so 70 s reads 2 minutes.
    expect(review.getByText('1 phút')).toBeInTheDocument()
    expect(await review.findByText('2 phút')).toBeInTheDocument()
    expect(review.getByText(/Thời lượng dự kiến khoảng/)).toHaveTextContent('Thời lượng dự kiến khoảng 2 phút')
    expect(await review.findByText('Dài hơn Ca ngắn (1 phút): không tạo được Tour ở Ca ngắn')).toBeInTheDocument()
    expect(review.queryByText(/tự tính khi lưu/)).not.toBeInTheDocument()
  })

  it('lets a kept start skip the clearance check, as the server does, but flags a newly placed one', async () => {
    clearanceMeters = 0.3
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    // The check needs the map package; the picker appears once it is parsed (jsdom never decodes the image itself).
    await within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).findByText(/Độ phân giải bản đồ/)
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.queryByText(/quá sát vật cản/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
    startFromPoi('poi-rev-parking')
    expect(await screen.findByText('Chưa sang bước tiếp được: điểm bắt đầu quá sát vật cản.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
  })

  // C4: a start copied from a POI comes back from the server a little off; it still reads as that POI.
  it('names the POI a saved start was copied from despite a 1e-7 deviation', async () => {
    currentRoute = { ...currentRoute, startX: 10.2 + 1e-7, startY: 21.6 - 1e-7, startYaw: 1e-7 }
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    const copy = within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByLabelText('POI làm điểm bắt đầu')
    expect(copy).toHaveValue('poi-rev-parking')
  })

  it('reads a start away from every POI as chosen on the map', async () => {
    currentRoute = { ...currentRoute, startX: 10.2 + 1e-3, startY: 21.6 }
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByLabelText('POI làm điểm bắt đầu')).toHaveValue('')
  })

  // ADR-0083: the server says the kept start is no verified POI; a new save must pick one.
  it('asks for a POI start when the edited revision starts at a free position', async () => {
    currentRoute = { ...currentRoute, startPoiRevisionId: null, startPoiName: null } as typeof currentRoute
    extraProposals = [{ ...proposals[2], id: 'p-bench', revision: { ...proposals[2].revision, id: 'poi-rev-bench', name: 'Bench', x: 12.6, y: 21.6 }, narration: null }]
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    const start = within(screen.getByRole('region', { name: 'Điểm bắt đầu' }))
    expect(start.getByRole('alert')).toHaveTextContent('Bản đang dùng bắt đầu ở một vị trí tự chọn, không phải POI đã đạt kiểm chứng.')
    expect(screen.getByText('Chưa sang bước tiếp được: chọn điểm bắt đầu là một POI đã đạt kiểm chứng.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    // A verified POI with no approved narration is a valid start.
    startFromPoi('poi-rev-bench')
    expect(start.queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
    fireEvent.click(screen.getByRole('button', { name: /^Tiếp/ }))
    expect(within(screen.getByRole('region', { name: 'Xem lại và lưu' })).getByText('POI Bench, robot quay hướng 0°')).toBeInTheDocument()
  })

  it('does not offer a stop as the start and names the stop a pose is too close to', async () => {
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    const start = within(screen.getByRole('region', { name: 'Điểm bắt đầu' }))
    expect(start.getByRole('option', { name: 'POI Verified entrance (đang là điểm dừng)' })).toBeDisabled()
    expect(start.getByRole('option', { name: 'POI Verified hall (đang là điểm dừng)' })).toBeDisabled()
    expect(start.getByRole('option', { name: 'POI Parking' })).toBeEnabled()
    // ADR-0065: no separate end pose to pick any more, so there is no second picker.
    expect(screen.queryByRole('radio', { name: /Về một vị trí riêng/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Vị trí kết thúc' })).not.toBeInTheDocument()
  })

  it('flags a start too close to a stop on the spot and blocks Next', async () => {
    extraProposals = [{ ...proposals[0], id: 'p-near', revision: { ...proposals[0].revision, id: 'poi-rev-near', name: 'Near hall', x: 11.9, y: 20.4 } }]
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    startFromPoi('poi-rev-near')
    expect(within(screen.getByRole('region', { name: 'Điểm bắt đầu' })).getByRole('alert')).toHaveTextContent('Điểm bắt đầu cách điểm dừng Verified hall 0,5 m, cần ít nhất 1 m.')
    expect(screen.getByText('Chưa sang bước tiếp được: điểm bắt đầu quá gần điểm dừng Verified hall.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
    // "Quay về điểm bắt đầu" is never measured against the stops.
    startFromPoi('poi-rev-parking')
    fireEvent.click(screen.getByRole('radio', { name: /Quay về điểm bắt đầu/ }))
    expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
  })

  describe('Viewer chooses the next stop (ADR-0065)', () => {
    const gate = () => [{ ...proposals[0], id: 'p-gate', revision: { ...proposals[0].revision, id: 'poi-rev-gate', name: 'Gate', x: 14, y: 24 } }]
    const saved = () => JSON.parse(String(requests.find(r => r.url.pathname === '/api/staff/routes' && r.init?.method === 'POST')!.init?.body))

    it('asks for at least 3 POIs and 30 s dwells, locks the return to the start and leaves the estimate to the server', async () => {
      extraProposals = gate()
      tourShifts = { days: [], recommendedMaxSeconds: 3600, quickTourWaitMinutes: 30, estimatedSpeedMetersPerSecond: 0.25 }
      renderAt('/staff/manage/routes/new')
      fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Vote tour' } })
      fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
      next()
      await screen.findByRole('checkbox', { name: /Verified entrance/ })
      fireEvent.click(screen.getByRole('switch', { name: /Cho Viewer chọn điểm tiếp theo/ }))
      expect(screen.getByText('POI đầu là điểm cố định, các POI sau do học sinh bầu.')).toBeInTheDocument()
      fireEvent.click(screen.getByRole('checkbox', { name: /Verified entrance/ }))
      fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
      expect(screen.getByText(/chọn ít nhất 3 điểm dừng khi cho Viewer chọn điểm tiếp theo/)).toBeInTheDocument()
      fireEvent.click(screen.getByRole('checkbox', { name: /Parking/ }))
      expect(screen.queryByText(/chọn ít nhất 3 điểm dừng/)).not.toBeInTheDocument()
      expect(screen.getByText('Điểm cố định')).toBeInTheDocument()
      expect(screen.getAllByText('Nên bằng thời lượng thuyết minh cộng khoảng 20 giây để học sinh bầu.')).toHaveLength(3)
      fireEvent.change(screen.getByLabelText('Thời gian dừng Verified entrance (giây)'), { target: { value: '20' } })
      expect(screen.getByText('Cần dừng ít nhất 30 giây để học sinh kịp bầu.')).toBeInTheDocument()
      expect(screen.getByText(/thời gian dừng ít nhất 30 giây khi cho Viewer chọn điểm tiếp theo/)).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeDisabled()
      fireEvent.change(screen.getByLabelText('Thời gian dừng Verified entrance (giây)'), { target: { value: '30' } })
      next()
      // The end is chosen and locked: a voting route always returns to its start.
      expect(screen.getByRole('radio', { name: /Quay về điểm bắt đầu/ })).toBeChecked()
      expect(screen.getByRole('radio', { name: /Quay về điểm bắt đầu/ })).toBeDisabled()
      expect(screen.getByRole('radio', { name: /Dừng tại điểm dừng cuối/ })).toBeDisabled()
      startFromPoi('poi-rev-gate')
      next()
      const review = within(screen.getByRole('region', { name: 'Xem lại và lưu' }))
      expect(review.getByText('Có. POI đầu là điểm cố định, các POI sau do học sinh bầu.')).toBeInTheDocument()
      expect(review.getByLabelText('Lộ trình robot đi')).toHaveTextContent('Bắt đầu → 1. Verified entrance → các POI còn lại theo phiếu bầu (Verified hall, Parking) → Kết thúc tại điểm bắt đầu')
      // No second formula in the web: the longest order is the server's.
      expect(review.getByText('Hệ thống tính thời lượng dự kiến khi lưu, dự phòng cho mọi thứ tự bình chọn.')).toBeInTheDocument()
      expect(review.queryByText(/Thời lượng dự kiến khoảng/)).not.toBeInTheDocument()
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      await waitFor(() => expect(saved()).toMatchObject({ viewerChoosesNextStop: true, endMode: 'POSE', startX: 14, startY: 24, endX: 14, endY: 24 }))
    })

    it('keeps all five selected POIs when voting is enabled and allows saving them', async () => {
      extraProposals = [...gate(), { ...proposals[0], id: 'p-fifth', revision: { ...proposals[0].revision, id: 'poi-rev-fifth', name: 'Fifth stop', x: 16, y: 24 } }]
      renderAt('/staff/manage/routes/route-1/edit')
      await screen.findByLabelText('Tên tuyến')
      fireEvent.click(screen.getByRole('button', { name: /Bước 2/ }))
      for (const name of ['Parking', 'Gate', 'Fifth stop'])
        fireEvent.click(await screen.findByRole('checkbox', { name: new RegExp(name) }))
      fireEvent.click(screen.getByRole('switch', { name: /Cho Viewer chọn điểm tiếp theo/ }))
      expect(screen.getAllByRole('checkbox', { checked: true })).toHaveLength(5)
      expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
      // Unticking a POI and choosing it again still works after the former four-POI limit.
      fireEvent.click(screen.getByRole('checkbox', { name: /Fifth stop/ }))
      expect(screen.getByRole('checkbox', { name: /Fifth stop/ })).toBeEnabled()
      fireEvent.click(screen.getByRole('checkbox', { name: /Fifth stop/ }))
      next()
      next()
      const save = screen.getByRole('button', { name: 'Lưu nháp' })
      expect(save).toBeEnabled()
      fireEvent.click(save)
      await waitFor(() => {
        const request = requests.find(r => r.url.pathname === '/api/staff/routes/route-1/revisions' && r.init?.method === 'POST')!
        const body = JSON.parse(String(request.init?.body))
        expect(body).toMatchObject({ viewerChoosesNextStop: true, endMode: 'POSE', endX: route.startX, endY: route.startY })
        expect(body.stops).toHaveLength(5)
      })
    })

    it('sends the switch off on an ordinary route', async () => {
      await fillNewRoute()
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      await waitFor(() => expect(saved()).toMatchObject({ viewerChoosesNextStop: false, endMode: 'LAST_POI' }))
    })

    it.each([
      ['ROUTE_VOTE_STOP_COUNT', 'Tuyến cho Viewer chọn điểm tiếp theo cần từ 3 đến 100 điểm dừng. Thêm hoặc bỏ điểm ở bước 2 rồi lưu lại.'],
      ['ROUTE_VOTE_DWELL_TOO_SHORT', 'Tuyến cho Viewer chọn điểm tiếp theo cần dừng ít nhất 30 giây ở mỗi điểm để học sinh kịp bầu. Sửa thời gian dừng ở bước 2 rồi lưu lại.'],
      ['ROUTE_VOTE_END_MUST_RETURN', 'Tuyến cho Viewer chọn điểm tiếp theo phải quay về điểm bắt đầu. Chọn Quay về điểm bắt đầu ở bước 3 rồi lưu lại.'],
      ['ROUTE_END_POSE_NOT_START', 'Điểm kết thúc chỉ được là điểm dừng cuối hoặc điểm bắt đầu. Chọn lại ở bước 3 rồi lưu lại.'],
    ])('explains %s in Vietnamese', async (code, text) => {
      createFailure = new Response(JSON.stringify({ success: false, message: 'Refused', data: null, errors: { code } }), { status: 409, headers: { 'Content-Type': 'application/json' } })
      await fillNewRoute()
      fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
      expect(await screen.findByText(text)).toBeInTheDocument()
    })

    it('asks to choose the end again for a revision saved with a separate end pose', async () => {
      currentRoute = { ...route, endMode: 'POSE', endX: 13, endY: 23, endYaw: 0 } as unknown as typeof route
      renderAt('/staff/manage/routes/route-1/edit')
      await screen.findByLabelText('Tên tuyến')
      fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
      expect(screen.getByText(/Bản đang dùng kết thúc ở một vị trí riêng/)).toBeInTheDocument()
      expect(screen.getByText(/chọn điểm kết thúc\./)).toBeInTheDocument()
      fireEvent.click(screen.getByRole('radio', { name: /Quay về điểm bắt đầu/ }))
      expect(screen.getByRole('button', { name: /^Tiếp/ })).toBeEnabled()
    })

    it('shows on the route page which legs the test runs still have to drive', async () => {
      currentRoute = { ...route, isSubmitted: true, verificationStatus: 'LEGS_INCOMPLETE', viewerChoosesNextStop: true,
        legCoverage: { requiredCount: 7, coveredCount: 6, missingLegs: [{ fromStopId: 'rrs-2', fromName: 'Verified hall', toStopId: 'rrs-1', toName: 'Verified entrance' }] } } as typeof route
      renderAt('/staff/manage/routes/route-1')
      expect(await screen.findByText('Đã đi 6/7 chặng. Còn thiếu 1 chặng: Verified hall → Verified entrance.')).toBeInTheDocument()
      expect(screen.getAllByText('Chạy thử chưa đủ chặng').length).toBeGreaterThan(0)
      expect(screen.getByText(/Chạy thử chưa đi đủ các chặng nên chưa tạo được Tour/)).toBeInTheDocument()
      expect(screen.queryByRole('link', { name: 'Tạo Tour' })).not.toBeInTheDocument()
    })

    it('says in the overview and on the catalog card that students vote for the next stop', async () => {
      currentRoute = { ...route, viewerChoosesNextStop: true } as typeof route
      const view = renderAt('/staff/manage/routes/route-1')
      const overview = await screen.findByRole('region', { name: 'Tổng quan tuyến' })
      expect(within(overview).getByText('Học sinh bình chọn đổi hướng')).toBeInTheDocument()
      expect(within(overview).getByText('Cho phép bình chọn')).toBeInTheDocument()
      view.unmount()
      renderAt('/staff/manage/routes')
      const card = (await screen.findByRole('link', { name: 'Library tour' })).closest('article')!
      expect(within(card).getByText('Học sinh bình chọn đổi hướng')).toBeInTheDocument()
    })

    it('says a fixed route does not take votes, and leaves its catalog card without the vote badge', async () => {
      const view = renderAt('/staff/manage/routes/route-1')
      const overview = await screen.findByRole('region', { name: 'Tổng quan tuyến' })
      expect(within(overview).getByText('Không, đi theo thứ tự cố định')).toBeInTheDocument()
      view.unmount()
      renderAt('/staff/manage/routes')
      const card = (await screen.findByRole('link', { name: 'Library tour' })).closest('article')!
      expect(within(card).queryByText('Học sinh bình chọn đổi hướng')).not.toBeInTheDocument()
    })
  })

  it('warns before saving that the Tours scheduled on the route keep the current revision (ADR-0034)', async () => {
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    await waitFor(() => expect(requests.some(request => request.url.pathname === '/api/staff/routes/route-1/scheduled-tours')).toBe(true))
    expect(screen.queryByText(/không tự đổi theo bản bạn sắp lưu/)).not.toBeInTheDocument()
  })

  it('names those Tours, each linking to its page', async () => {
    scheduledTours = [{ id: 'tour-9', name: 'Tour sáng thứ Bảy', scheduledStartAt: '2099-01-03T01:15:00Z', state: 'READY' }]
    renderAt('/staff/manage/routes/route-1/edit')
    expect(await screen.findByText('1 Tour đã lên lịch trên tuyến này vẫn chạy bản đã chọn lúc tạo, không tự đổi theo bản bạn sắp lưu. Muốn Tour đi theo bản mới, chờ bản mới chạy thử đạt rồi hủy Tour và tạo lại.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Tour sáng thứ Bảy' })).toHaveAttribute('href', '/staff/manage/tours/tour-9')
  })

  it('opens every step of an existing route and keeps its saved start', async () => {
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    expect(screen.getByRole('button', { name: /Bước 4/ })).toBeEnabled()
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(within(screen.getByRole('region', { name: 'Xem lại và lưu' })).getByText('x 11.40 m · y 21.60 m')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Lưu nháp' })).toBeEnabled()
  })

  // E1: an edit that changes nothing would save a copy of the revision in use.
  // Saved after the fixtures' narration was approved (15/11), so saving again would take no new wording either.
  const savedAfterNarration = (over: Partial<typeof route> = {}) => {
    currentRoute = { ...currentRoute, ...over, revisionHistory: currentRoute.revisionHistory.map(item => ({ ...item, createdAt: '2026-11-16T10:00:00Z' })) }
  }

  it('locks both Save buttons when nothing changed and points an unsubmitted save to the route page', async () => {
    savedAfterNarration()
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    const hint = 'Chưa thay đổi gì so với bản đang dùng, nên không cần lưu. Muốn gửi Kỹ thuật chạy thử thì bấm Gửi chạy thử ở trang tuyến.'
    expect(screen.getByText(hint)).toBeInTheDocument()
    for (const name of ['Lưu nháp', 'Lưu và gửi chạy thử']) {
      const button = screen.getByRole('button', { name })
      expect(button).toBeDisabled()
      expect(button).toHaveAccessibleDescription(hint)
    }
    fireEvent.submit(screen.getByRole('button', { name: 'Lưu nháp' }).closest('form')!)
    expect(requests.some(request => request.init?.method === 'POST')).toBe(false)
  })

  it('says only that nothing changed on a submitted save, which needs no trip to the route page', async () => {
    savedAfterNarration({ isSubmitted: true, verificationStatus: 'PASS' })
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(screen.getByText('Chưa thay đổi gì so với bản đang dùng, nên không cần lưu.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Lưu và gửi chạy thử' })).toBeDisabled()
  })

  // E2: a rename is a change, and it keeps the path's result.
  it('saves a rename and says it keeps the passed run, on step 4 and in the toast', async () => {
    savedAfterNarration({ isSubmitted: true, verificationStatus: 'PASS' })
    renderAt('/staff/manage/routes/route-1/edit')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Library tour mới' } })
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(screen.getByText('Chỉ đổi tên tuyến: đường đi không đổi nên bản mới giữ kết quả chạy thử đạt, không cần chạy lại.')).toBeInTheDocument()
    const save = screen.getByRole('button', { name: 'Lưu nháp' })
    expect(save).toBeEnabled()
    expect(save).not.toHaveAttribute('aria-describedby')
    fireEvent.click(save)
    await waitFor(() => expect(useToastStore.getState().toasts.at(-1)).toMatchObject({
      title: 'Đã lưu “Library tour mới”, chưa gửi chạy thử', detail: expect.stringMatching(/^Đường đi không đổi nên giữ kết quả chạy thử đạt/) }))
    const body = JSON.parse(String(requests.find(request => request.url.pathname === '/api/staff/routes/route-1/revisions')!.init!.body))
    expect(body.name).toBe('Library tour mới')
  })

  // F2: a kept failed run clears by fixing the path, or by Technical passing the same path when the path was not the cause.
  it('names both ways out of a kept failed run, on step 4 and in the toast', async () => {
    savedAfterNarration({ isSubmitted: true, verificationStatus: 'FAIL' })
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.change(screen.getByLabelText('Mô tả'), { target: { value: 'Mô tả mới' } })
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(screen.getByText('Chỉ đổi mô tả: đường đi không đổi nên bản mới giữ kết quả chạy thử không đạt. Nếu lỗi do đường đi thì sửa đường đi rồi gửi lại; nếu không thì nhờ Kỹ thuật chạy lại cùng đường đi.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
    await waitFor(() => expect(useToastStore.getState().toasts.at(-1)?.detail).toMatch(/^Đường đi không đổi nên giữ kết quả chạy thử không đạt\. Nếu lỗi do đường đi thì sửa rồi gửi lại; nếu không, nhờ Kỹ thuật chạy lại\./))
  })

  // F1: the route page lists what keeps the run and what needs a new one, matching routeChanges.
  it('says on the route page which edits keep the run result', async () => {
    renderAt('/staff/manage/routes/route-1')
    // C3: one line under the buttons; when a new run is needed is folded, in the Technical page's words.
    expect(await screen.findByText('Lưu sẽ tạo bản mới; Tour đã tạo vẫn dùng bản cũ.')).toBeInTheDocument()
    const details = screen.getByText('Khi nào phải chạy thử lại?').closest('details')!
    expect(details).not.toHaveAttribute('open')
    expect(details).toHaveTextContent('Đổi đường đi (thêm, bớt, đổi thứ tự điểm dừng, đổi góc nhìn camera, điểm đầu, điểm cuối hoặc bản đồ) thì bản mới cần chạy thử lại.')
    expect(details).toHaveTextContent('Chỉ đổi tên, mô tả, thời gian dừng hoặc thuyết minh thì giữ kết quả chạy thử của đường đi, không cần chạy lại.')
  })

  // ADR-0060: each stop opens the narration saved with the revision, the words its Tours read.
  it('opens the saved narration of each stop on the route page', async () => {
    const entrance = { ...currentRoute.stops[0], narrationText: 'Chào mừng các em tới sảnh chính.' }
    currentRoute = { ...currentRoute, stops: [entrance, currentRoute.stops[1]] }
    renderAt('/staff/manage/routes/route-1')
    const open = await screen.findByRole('button', { name: 'Xem lời thuyết minh Verified entrance' })
    expect(open).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Chào mừng các em tới sảnh chính.')).not.toBeInTheDocument()
    fireEvent.click(open)
    expect(screen.getByRole('button', { name: 'Ẩn lời thuyết minh Verified entrance' })).toHaveAttribute('aria-expanded', 'true')
    expect(within(screen.getByRole('region', { name: 'Lời thuyết minh Verified entrance' })).getByText('Chào mừng các em tới sảnh chính.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Mở tất cả lời thuyết minh' }))
    expect(within(screen.getByRole('region', { name: 'Lời thuyết minh Verified hall' })).getByText('Điểm này chưa có lời thuyết minh đã duyệt khi lưu tuyến.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Thu gọn tất cả' }))
    expect(screen.queryByRole('region', { name: /Lời thuyết minh/ })).not.toBeInTheDocument()
  })

  // ADR-0060: saving again is how a route takes narration approved after its save, so that is not "nothing changed".
  it('lets an otherwise unchanged route be saved again to take newly approved narration, keeping the passed run', async () => {
    currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'PASS' }
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 4/ }))
    expect(screen.getByText('Chỉ cập nhật thuyết minh mới duyệt 2 điểm: đường đi không đổi nên bản mới giữ kết quả chạy thử đạt, không cần chạy lại.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Lưu nháp' })).toBeEnabled()
  })

  it('says when a tested route can start a Tour, and why not otherwise', async () => {
    const run = { id: 'run-1', routeRevisionId: 'route-rev-1', robotCode: 'amr-01', checkedByUserId: 'tech-1', participatingStaffUserId: 'staff-1', resultCode: 'PASS', allStopsReached: true, safelyStopped: true, localizationPassed: true, measuredDurationSeconds: 600, failureReason: null, evidenceNote: 'ok', checkedAt: '2026-10-28T10:00:00Z', measurementBasis: 'TOTAL_WITH_DWELL' }
    const tested = { ...currentRoute, isSubmitted: true, verificationStatus: 'PASS', effectiveTestRunId: 'run-1', testRuns: [run], scheduleFit: 'FITS' as const, expectedDurationSeconds: 1500 }
    currentRoute = tested
    const ready = renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText(/Dùng được để tạo Tour/)).toBeInTheDocument()
    expect(screen.getByText('Thời lượng dự kiến: 25 phút (tự tính từ thời gian dừng và quãng đường)')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Tạo Tour' })).toHaveAttribute('href', '/staff/manage/tours/new?route=route-rev-1')
    expect(screen.queryByText(/Chưa xếp lịch/)).not.toBeInTheDocument()
    ready.unmount()

    // A PASS recorded before ADR-0035 no longer matters: the length is estimated from the revision.
    currentRoute = { ...tested, testRuns: [{ ...run, measurementBasis: null }] }
    const old = renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText(/Dùng được để tạo Tour/)).toBeInTheDocument()
    expect(screen.queryByText(/Cần chạy thử lại/)).not.toBeInTheDocument()
    old.unmount()

    currentRoute = { ...tested, isActive: false }
    renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText(/Tuyến đang ngừng sử dụng nên chưa tạo được Tour mới/)).toBeInTheDocument()
  })

  // ADR-0062: a current revision with a retired POI takes no new Tour, and both route pages say so.
  it('labels a current revision with a retired POI and offers no Tour on it', async () => {
    const run = { id: 'run-1', routeRevisionId: 'route-rev-1', robotCode: 'amr-01', checkedByUserId: 'tech-1', participatingStaffUserId: 'staff-1', resultCode: 'PASS', allStopsReached: true, safelyStopped: true, localizationPassed: true, measuredDurationSeconds: 600, failureReason: null, evidenceNote: 'ok', checkedAt: '2026-10-28T10:00:00Z', measurementBasis: 'TOTAL_WITH_DWELL' }
    currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'PASS', effectiveTestRunId: 'run-1', testRuns: [run], retiredPoiNames: ['Verified hall'] } as typeof route
    const catalog = renderAt('/staff/manage/routes')
    // The list gives it that status instead of "Đã chạy thử đạt", so it never reads as usable.
    expect(await screen.findByText('Có POI ngưng dùng')).toHaveAttribute('title', 'POI đã ngưng dùng: Verified hall')
    expect(screen.queryByText('Đã chạy thử đạt')).not.toBeInTheDocument()
    catalog.unmount()
    renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText(/Tuyến có POI đã ngưng dùng: Verified hall\. Không tạo được Tour mới trên phiên bản này; Tour đã tạo vẫn chạy như cũ\./)).toBeInTheDocument()
    expect(screen.getByText('Có POI ngưng dùng')).toBeInTheDocument()
    expect(screen.getByText('Đã chạy thử đạt · chưa tạo được Tour mới (có POI ngưng dùng)')).toBeInTheDocument()
    expect(screen.queryByText(/Dùng được để tạo Tour/)).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Tạo Tour' })).not.toBeInTheDocument()
  })

  it('shows Staff why the route failed on its page, at the top of the edit form, and beside a retired POI in the list', async () => {
    const run = { id: 'run-9', routeRevisionId: 'route-rev-1', robotCode: 'amr-01', checkedByUserId: 'tech-1', participatingStaffUserId: 'staff-1', resultCode: 'FAIL', allStopsReached: false, safelyStopped: true, localizationPassed: false, measuredDurationSeconds: 600, failureReason: 'Kẹt ở cửa', evidenceNote: 'ok', checkedAt: '2026-11-16T12:09:00Z', measurementBasis: 'TOTAL_WITH_DWELL', checkedByName: 'Kỹ thuật Minh', participatingStaffName: 'Lan Staff' }
    currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'FAIL', effectiveTestRunId: 'run-9', testRuns: [run], retiredPoiNames: ['Verified hall'] } as typeof route
    const catalog = renderAt('/staff/manage/routes')
    expect(await screen.findByText('Có POI ngưng dùng')).toBeInTheDocument()
    expect(screen.getByText('Chạy thử không đạt')).toBeInTheDocument()
    catalog.unmount()

    const page = renderAt('/staff/manage/routes/route-1')
    const banner = await screen.findByRole('region', { name: 'Kết quả chạy thử không đạt' })
    expect(within(banner).getByText('Lý do: Kẹt ở cửa')).toBeInTheDocument()
    expect(within(within(banner).getByRole('list', { name: 'Mục không đạt' })).getAllByRole('listitem').map(item => item.textContent)).toEqual(['đi đủ điểm dừng', 'định vị'])
    expect(within(banner).getByText('Robot amr-01 · Staff đi cùng Lan Staff · ghi bởi Kỹ thuật Minh · ghi lúc 16/11 19:09')).toBeInTheDocument()
    // D7: one "Sửa tuyến" button, in the header; the banner and the retired-POI notice only say what to do.
    expect(within(banner).queryByRole('link', { name: 'Sửa tuyến' })).not.toBeInTheDocument()
    // A3: a path fault is edited; a robot fault is rerun by Technical on this save.
    expect(within(banner).getByText('Lỗi do đường đi (điểm dừng, thứ tự, điểm bắt đầu): bấm Sửa tuyến ở đầu trang rồi gửi chạy thử lại.')).toBeInTheDocument()
    expect(within(banner).getByText('Lỗi do robot: không cần sửa tuyến. Kỹ thuật sửa robot rồi ghi lần chạy mới trên bản này.')).toBeInTheDocument()
    expect(screen.getByText(/Tuyến có POI đã ngưng dùng: Verified hall\..*Bấm Sửa tuyến ở đầu trang để lưu phiên bản mới không có POI này, hoặc dùng lại POI\./)).toBeInTheDocument()
    expect(screen.getAllByRole('link', { name: 'Sửa tuyến' })).toHaveLength(1)
    expect(screen.getByRole('link', { name: 'Sửa tuyến' })).toHaveAttribute('href', '/staff/manage/routes/route-1/edit')
    // B6: the run is in the change history under its save.
    expect(screen.getByText(/Chạy thử 16\/11 19:09 · Không đạt · robot amr-01/)).toBeInTheDocument()
    page.unmount()

    renderAt('/staff/manage/routes/route-1/edit')
    expect(within(await screen.findByRole('region', { name: 'Kết quả chạy thử không đạt' })).getByText('Lý do: Kẹt ở cửa')).toBeInTheDocument()
  })

  it('gives no next step in the fail banner of an older save', async () => {
    const run = { id: 'run-9', routeRevisionId: 'route-rev-1', robotCode: 'amr-01', checkedByUserId: 'tech-1', participatingStaffUserId: 'staff-1', resultCode: 'FAIL', allStopsReached: false, safelyStopped: true, localizationPassed: true, measuredDurationSeconds: 600, failureReason: 'Kẹt ở cửa', evidenceNote: 'ok', checkedAt: '2026-11-16T12:09:00Z', measurementBasis: 'TOTAL_WITH_DWELL' }
    const first = { ...route.revisionHistory[0], isSubmitted: true, verificationStatus: 'FAIL', effectiveTestRunId: 'run-9' }
    currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'FAIL', effectiveTestRunId: 'run-9', testRuns: [run],
      revisionHistory: [first, { ...first, revisionId: 'route-rev-2', revisionNumber: 2, isSubmitted: false, verificationStatus: 'NOT_CHECKED', effectiveTestRunId: null }] } as typeof route
    renderAt('/staff/manage/routes/route-1?revisionId=route-rev-1')
    const banner = await screen.findByRole('region', { name: 'Kết quả chạy thử không đạt' })
    expect(within(banner).getByText('Lý do: Kẹt ở cửa')).toBeInTheDocument()
    expect(within(banner).queryByText(/^Lỗi do/)).not.toBeInTheDocument()
  })

  // A4: stopping a route that waits for its run tells Staff that Technical will not run it.
  it('says in the stop dialog that a waiting route needs no run, and only then', async () => {
    currentRoute = { ...currentRoute, isSubmitted: true, verificationStatus: 'NOT_TESTED' }
    const waiting = renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('button', { name: 'Ngừng sử dụng' }))
    const sentence = 'Tuyến đang chờ Kỹ thuật chạy thử; Kỹ thuật sẽ thấy tuyến đã ngừng dùng và không cần chạy.'
    expect(await within(screen.getByRole('dialog')).findByText(sentence)).toBeInTheDocument()
    waiting.unmount()

    currentRoute = { ...currentRoute, verificationStatus: 'PASS' }
    renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('button', { name: 'Ngừng sử dụng' }))
    const dialog = within(screen.getByRole('dialog'))
    expect(dialog.getByText(/Tuyến sẽ không dùng được cho Tour mới/)).toBeInTheDocument()
    expect(dialog.queryByText(sentence)).not.toBeInTheDocument()
  })

  // D5: a save whose result comes from a run recorded on another save with the same path names that run in the history.
  it('names the run and save behind a history row whose result was recorded on another save', async () => {
    const fail = { id: 'run-9', routeRevisionId: 'route-rev-1', robotCode: 'amr-01', checkedByUserId: 'tech-1', participatingStaffUserId: 'staff-1', resultCode: 'FAIL', allStopsReached: true, safelyStopped: true, localizationPassed: false, measuredDurationSeconds: 600, failureReason: 'Lệch', evidenceNote: 'ok', checkedAt: '2026-11-16T12:09:00Z', measurementBasis: 'TOTAL_WITH_DWELL' }
    const pass = { ...fail, id: 'run-pass', resultCode: 'PASS', localizationPassed: true, failureReason: null, checkedAt: '2026-11-17T02:00:00Z' }
    const first = { ...route.revisionHistory[0], isSubmitted: true, verificationStatus: 'FAIL', effectiveTestRunId: 'run-9', createdAt: '2026-11-16T11:51:00Z' }
    const second = { ...first, revisionId: 'route-rev-2', revisionNumber: 2, createdAt: '2026-11-16T05:23:00Z' }
    const third = { ...first, revisionId: 'route-rev-3', revisionNumber: 3, verificationStatus: 'PASS', effectiveTestRunId: 'run-pass', createdAt: '2026-11-17T01:00:00Z' }
    currentRoute = { ...currentRoute, revisionId: 'route-rev-2', revisionNumber: 2, isSubmitted: true, verificationStatus: 'FAIL', effectiveTestRunId: 'run-9', testRuns: [fail, pass], revisionHistory: [third, second, first] } as unknown as typeof route
    renderAt('/staff/manage/routes/route-1?revisionId=route-rev-2')
    await screen.findByRole('region', { name: 'Kết quả chạy thử không đạt' })
    const history = within(screen.getByText('Lịch sử thay đổi').closest('details')!)
    // Round 7 (4.4): one name for a revision, "Phiên bản {n} ({dd/MM HH:mm})", also for the save a run came from.
    expect(history.getByText('Phiên bản 2 (16/11 12:23) · Chạy thử không đạt (theo lần chạy 16/11 19:09 trên phiên bản 1 (16/11 18:51)) (đang xem)')).toBeInTheDocument()
    // The save the run was recorded on reads plainly.
    expect(history.getByRole('link', { name: 'Phiên bản 1 (16/11 18:51) · Chạy thử không đạt' })).toBeInTheDocument()
    expect(history.getByRole('link', { name: 'Phiên bản 3 (17/11 08:00) · Đã chạy thử đạt (theo lần chạy 17/11 09:00 trên phiên bản 1 (16/11 18:51))' })).toBeInTheDocument()
  })

  it('labels a route too long for one shift in red and one over the recommendation in amber', async () => {
    currentRoute = { ...route, isSubmitted: true, verificationStatus: 'PASS', scheduleFit: 'TOO_LONG_FOR_SHIFT', expectedDurationSeconds: 6000 } as typeof route
    const catalog = renderAt('/staff/manage/routes')
    expect(await screen.findByText('Quá dài cho 1 ca')).toBeInTheDocument()
    catalog.unmount()
    const detail = renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText('Quá dài cho 1 ca')).toBeInTheDocument()
    expect(screen.getByText(/Chưa tạo được Tour: Dự kiến 100 phút, vượt thời lượng tối đa của mọi ca/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Tạo Tour' })).not.toBeInTheDocument()
    detail.unmount()
    currentRoute = { ...currentRoute, scheduleFit: 'OVER_RECOMMENDED', expectedDurationSeconds: 4000 } as typeof route
    renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText('Dài hơn mức khuyến nghị')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Tạo Tour' })).toBeInTheDocument()
  })

  it('explains a submit refused because the map lost its technical check', async () => {
    submissionFailure = 409
    submissionFailureBody = { success: false, message: 'Không có robot nào đạt.', errors: { code: 'TECHNICAL_CHECK_NOT_PASSED', fields: null } }
    renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('button', { name: 'Gửi chạy thử' }))
    expect(await screen.findByText(/Nhờ Kỹ thuật kiểm tra lại bản đồ/)).toBeInTheDocument()
    expect(currentRoute.isSubmitted).toBe(false)
  })

  it('chooses and drops a stop from the map beside the list, without a pass badge on every row', async () => {
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Map pick' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('button', { name: 'Chọn Verified hall' }))
    expect(screen.getByRole('checkbox', { name: /Verified hall/ })).toBeChecked()
    fireEvent.click(screen.getByRole('button', { name: 'Bỏ chọn Verified hall' }))
    expect(screen.getByRole('checkbox', { name: /Verified hall/ })).not.toBeChecked()
    expect(screen.queryByText('Đã đạt')).not.toBeInTheDocument()
  })

  it('shows the start on the map without letting it be placed there, and keeps radians under technical details', async () => {
    renderAt('/staff/manage/routes/route-1/edit')
    await screen.findByLabelText('Tên tuyến')
    fireEvent.click(screen.getByRole('button', { name: /Bước 3/ }))
    const start = within(screen.getByRole('region', { name: 'Điểm bắt đầu' }))
    // ADR-0083: the start is a verified POI picked from the list, so the map only shows it.
    expect(await start.findByText('Vị trí đã khóa, chỉ xem và di chuyển bản đồ.')).toBeInTheDocument()
    expect(start.queryByText('Bấm vào bản đồ để đặt điểm bắt đầu.')).not.toBeInTheDocument()
    expect(start.getByText('0°')).toBeInTheDocument()
    expect(start.getByText('Chi tiết kỹ thuật').closest('details')).not.toHaveAttribute('open')
  })

  it('saves stops in the order shown after moving one up', async () => {
    renderAt('/staff/manage/routes/new')
    fireEvent.change(await screen.findByLabelText('Tên tuyến'), { target: { value: 'Ordered' } })
    fireEvent.change(screen.getByLabelText('Bản đồ'), { target: { value: 'map-v1' } })
    next()
    fireEvent.click(await screen.findByRole('checkbox', { name: /Verified entrance/ }))
    fireEvent.click(screen.getByRole('checkbox', { name: /Verified hall/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Đưa Verified hall lên' }))
    fireEvent.change(screen.getByLabelText('Thời gian dừng Verified hall (giây)'), { target: { value: '45' } })
    expect(screen.getAllByRole('checkbox').slice(0, 2).map(box => box.closest('label')?.textContent)).toEqual([expect.stringContaining('Verified hall'), expect.stringContaining('Verified entrance')])
    next()
    startFromPoi('poi-rev-parking')
    next()
    expect(within(screen.getByRole('region', { name: 'Xem lại và lưu' })).getAllByRole('listitem').map(item => item.textContent)).toEqual(['Verified hall · dừng 45 giây', 'Verified entrance · dừng 30 giây'])
    fireEvent.click(screen.getByRole('button', { name: 'Lưu nháp' }))
    await waitFor(() => expect(requests.some(r => r.url.pathname === '/api/staff/routes' && r.init?.method === 'POST')).toBe(true))
    const body = JSON.parse(String(requests.find(r => r.url.pathname === '/api/staff/routes' && r.init?.method === 'POST')!.init?.body))
    expect(body.stops.map((stop: { poiRevisionId: string; dwellSeconds: number }) => [stop.poiRevisionId, stop.dwellSeconds])).toEqual([['poi-rev-hall', 45], ['poi-rev-pass', 30]])
  })

  it('shows the route in plain words and keeps identifiers under technical details', async () => {
    currentRoute = { ...route, isSubmitted: true, verificationStatus: 'NOT_TESTED', dwellDurationSeconds: 120 } as typeof route
    renderAt('/staff/manage/routes/route-1')
    expect(await screen.findByText(/Đang chờ Kỹ thuật chạy thử/)).toBeInTheDocument()
    expect(screen.getAllByText('Chờ chạy thử').length).toBeGreaterThan(0)
    expect(screen.getByText('2 phút')).toBeInTheDocument()
    expect(screen.queryByText('NOT_TESTED')).not.toBeInTheDocument()
    expect(screen.getByText('Thông tin kỹ thuật').closest('details')).not.toHaveAttribute('open')
  })

  it('reads the requested revision ID from the route history link', async () => {
    renderAt('/staff/manage/routes/route-1?revisionId=route-rev-old')
    expect(await screen.findByRole('heading', { name: 'Library tour' })).toBeInTheDocument()
    const detail = requests.find(r => r.url.pathname === '/api/routes/route-1/revisions')!
    expect(detail.url.searchParams.get('revisionId')).toBe('route-rev-old')
  })

  it('shows pending state, saves a successful submit and refreshes route data', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    await client.fetchQuery({ queryKey: ['versioned-routes'], queryFn: () => versionedRoutesApi.list() })
    const catalogReads = requests.filter(item => item.url.pathname === '/api/routes' && item.init?.method !== 'POST').length
    renderAt('/staff/manage/routes/route-1', client)
    const submit = await screen.findByRole('button', { name: 'Gửi chạy thử' })
    fireEvent.click(submit)
    expect(await screen.findByRole('button', { name: 'Đang gửi…' })).toBeDisabled()
    expect(await screen.findByRole('status')).toHaveTextContent(/Đang chờ Kỹ thuật chạy thử/)
    await waitFor(() => expect(requests.filter(item => item.url.pathname === '/api/routes/route-1/revisions').length).toBeGreaterThan(1))
    await waitFor(() => expect(requests.filter(item => item.url.pathname === '/api/routes' && item.init?.method !== 'POST').length).toBeGreaterThan(catalogReads))
    expect(currentRoute.isSubmitted).toBe(true)
  })

  it('keeps a stale submit unsent as success and requires explicit reload after conflict', async () => {
    submissionFailure = 409
    renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('button', { name: 'Gửi chạy thử' }))
    expect(await screen.findByText(/Tuyến hoặc dữ liệu nguồn đã thay đổi/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Tải lại tuyến' })).toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    expect(currentRoute.isSubmitted).toBe(false)
    expect(requests.filter(item => item.url.pathname.endsWith('/submit'))).toHaveLength(1)
    fireEvent.click(screen.getByRole('button', { name: 'Tải lại tuyến' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Tải lại tuyến' })).not.toBeInTheDocument())
    expect(requests.filter(item => item.url.pathname.endsWith('/submit'))).toHaveLength(1)
  })

  it('shows server submit failures without changing the revision to submitted', async () => {
    submissionFailure = 500
    renderAt('/staff/manage/routes/route-1')
    fireEvent.click(await screen.findByRole('button', { name: 'Gửi chạy thử' }))
    expect(await screen.findByText(/Máy chủ chưa xử lý được yêu cầu/)).toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    expect(currentRoute.isSubmitted).toBe(false)
    expect(screen.getByRole('button', { name: 'Gửi chạy thử' })).toBeEnabled()
  })

  it('keeps historical revisions readable but does not offer submit for an older revision', async () => {
    const historical = { ...route, revisionHistory: [...route.revisionHistory,
      { ...route.revisionHistory[0], revisionId: 'route-rev-2', revisionNumber: 2, isSubmitted: false }] }
    currentRoute = historical
    renderAt('/staff/manage/routes/route-1?revisionId=route-rev-1')
    expect(await screen.findByRole('heading', { name: 'Library tour' })).toBeInTheDocument()
    expect(screen.getByText(/^Đây là phiên bản 1 \(\d\d\/\d\d \d\d:\d\d\), chỉ xem được\.$/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Gửi chạy thử' })).not.toBeInTheDocument()
  })
})
