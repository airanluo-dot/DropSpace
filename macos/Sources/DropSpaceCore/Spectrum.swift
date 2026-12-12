import Foundation
#if canImport(Accelerate)
import Accelerate
#endif

public enum AudioCaptureMode: Sendable { case stopped, processLoopback, unavailable }
public struct SpectrumFrame: Sendable, Equatable {
    public var mode: AudioCaptureMode
    public var bands: [Double]
    /// Peak dB envelope for the glow and the music background, independent of the bars.
    public var responseBands: [Double]
    public var revision: UInt64
    public init(mode: AudioCaptureMode = .stopped, bands: [Double] = Array(repeating: 0, count: 6),
                responseBands: [Double]? = nil, revision: UInt64 = 0) {
        self.mode = mode; self.bands = bands; self.responseBands = responseBands ?? bands; self.revision = revision
    }
}

/// Windows 1.4 six-band profile, derived from apple-like-waves (MIT, bundled in Resources).
/// The capture actor supplies the actual HAL sample rate. No resampling or synthetic beats.
public struct SpectrumAnalyzer: Sendable {
    public static let sampleCount = 2_048
    public static let bandCount = 6
    private static let edges: [Double] = [20, 81, 170, 527, 1500, 4500, 10000]
    private static let calibration = [1.828, 1.765, 1.324, 1.351, 1.369, 1.424]
    private static let gain = [0.706, 0.706, 0.433, 0.433, 0.339, 0.300]
    private static let exponent = [1.15, 0.85, 0.75, 0.85, 0.70, 0.75]
    private static let punch = [3.45, 2.07, 3.45, 11.5, 1.38, 1.38]
    private static let hann = (0..<sampleCount).map { Float(0.5 - 0.5 * cos(2 * .pi * Double($0) / Double(sampleCount))) }
    private static let silence = [Double](repeating: 0, count: bandCount)
    private var pcm = [Float](repeating: 0, count: sampleCount)
    private var real = [Float](repeating: 0, count: sampleCount)
    private var imaginary = [Float](repeating: 0, count: sampleCount)
    private var slow = silence, previous = silence, older = silence, oldest = silence, response = silence
    private var write = 0, pending = 0, silent = sampleCount
    private var revision: UInt64 = 0
    private let hop: Int
    private let binWidth: Double
    private let responseBins: [Range<Int>]
    private let attack: Double, release: Double, slowAlpha: Double
    public init(sampleRate: Double) {
        precondition(sampleRate.isFinite && sampleRate > 0)
        let step = max(1, Int((sampleRate / 60).rounded(.toNearestOrEven)))
        let width = sampleRate / Double(Self.sampleCount)
        hop = step; binWidth = width
        slowAlpha = 1 - exp(-Double(step) / sampleRate / 0.8)
        attack = 1 - pow(0.2, Double(step) / Double(Self.sampleCount))
        release = 1 - pow(0.75, Double(step) / Double(Self.sampleCount))
        responseBins = (0..<Self.bandCount).map { band in
            let low = 60 * pow(250, Double(band) / 6)
            let high = 60 * pow(250, Double(band + 1) / 6)
            let begin = min(Self.sampleCount / 2 - 1, max(1, Int(low / width)))
            let end = min(Self.sampleCount / 2, max(begin + 1, Int(ceil(high / width))))
            return begin..<end
        }
    }
    public mutating func add(_ sample: Double) -> SpectrumFrame? {
        let value = Float(min(1, max(-1, sample.isFinite ? sample : 0)))
        pcm[write] = value
        write = (write + 1) & (Self.sampleCount - 1)
        silent = value == 0 ? min(Self.sampleCount, silent + 1) : 0
        pending += 1
        guard pending >= hop else { return nil }
        pending = 0
        var levels = Self.silence
        let n = Self.sampleCount
        if silent != n {
            transform()
            var band = 0
            for bin in 0..<(n / 2) {
                let hz = Double(bin) * binWidth
                // Match the reference's packed DC/Nyquist bin and the weight
                // applied to the first bin crossing each band edge.
                let raw = hypotf(real[bin], bin == 0 ? real[n / 2] : imaginary[bin])
                real[bin] = raw
                var magnitude = Double(raw)
                let low = Self.edges[band], high = Self.edges[band + 1]
                if hz < low || hz > high {
                    while band < Self.bandCount - 1 && hz >= Self.edges[band + 1] { band += 1 }
                    magnitude /= high - low
                }
                levels[band] += magnitude
            }
        }
        let scale = 8 / Double(n) * sqrt(8.0 / 3)
        for i in 0..<Self.bandCount {
            let value = min(1, pow(levels[i] * scale * Self.gain[i] / Self.calibration[i], Self.exponent[i]))
            slow[i] += (value - slow[i]) * slowAlpha
            let reference = 0.5 * previous[i] + 0.3 * older[i] + 0.2 * oldest[i]
            let rise = max(0, value - reference)
            let gate = min(1, max(0, 1 - slow[i] / 0.35))
            let shape = min(1, max(0, (rise - 0.01) / 0.05))
            levels[i] = min(1, value + (Self.punch[i] * gate + 1.05) * rise * shape)
            oldest[i] = older[i]; older[i] = previous[i]; previous[i] = value
            let peak = silent == n ? 0 : Double(real[responseBins[i]].max() ?? 0)
            let level = min(1, max(0, (20 * log10(max(peak * 4 / Double(n), 0.00001)) + 70) / 70))
            response[i] += (level - response[i]) * (level > response[i] ? attack : release)
            if response[i] < 1e-8 { response[i] = 0 }
        }
        revision &+= 1
        return SpectrumFrame(mode: .processLoopback, bands: levels, responseBands: response, revision: revision)
    }

    #if canImport(Accelerate)
    /// Immutable vDSP setup, data lives in each analyzer's private buffers.
    private final class Plan: @unchecked Sendable {
        let setup = vDSP_create_fftsetup(11, FFTRadix(kFFTRadix2))!
        deinit { vDSP_destroy_fftsetup(setup) }
    }
    private static let plan = Plan()
    #endif
    private mutating func transform() {
        let n = Self.sampleCount
        for i in 0..<n {
            real[i] = pcm[(write + i) & (n - 1)] * Self.hann[i]
            imaginary[i] = 0
        }
        #if canImport(Accelerate)
        real.withUnsafeMutableBufferPointer { r in
            imaginary.withUnsafeMutableBufferPointer { i in
                var signal = DSPSplitComplex(realp: r.baseAddress!, imagp: i.baseAddress!)
                vDSP_fft_zip(Self.plan.setup, &signal, 1, 11, FFTDirection(kFFTDirection_Forward))
            }
        }
        #else
        // The portable Core build retains the radix-two reference transform.
        var reverse = 0
        for index in 1..<n {
            var bit = n >> 1
            while reverse & bit != 0 { reverse ^= bit; bit >>= 1 }
            reverse ^= bit
            if index < reverse { real.swapAt(index, reverse) }
        }
        var length = 2
        while length <= n {
            for j in 0..<(length / 2) {
                let angle = -2 * Double.pi * Double(j) / Double(length)
                let wx = Float(cos(angle)), wy = Float(sin(angle))
                for i in stride(from: j, to: n, by: length) {
                    let odd = i + length / 2
                    let x = wx * real[odd] - wy * imaginary[odd]
                    let y = wy * real[odd] + wx * imaginary[odd]
                    real[odd] = real[i] - x; imaginary[odd] = imaginary[i] - y
                    real[i] += x; imaginary[i] += y
                }
            }
            length <<= 1
        }
        #endif
    }
}

/// One spring bank follows the selected recording across every visible surface.
public struct CapsuleSpectrumMotion: Sendable {
    public private(set) var positions = [Double](repeating: 0, count: 6)
    private var velocities = [Double](repeating: 0, count: 6)
    public private(set) var isMoving = false
    public init() {}
    public mutating func advance(_ bands: [Double], playing: Bool, reducedMotion: Bool, elapsed: Double) {
        let dt = min(1.0 / 30, max(0, elapsed))
        let omega = 8.95 / (playing ? 0.325 : 0.60)
        let damping = playing ? 0.83 : 1.0
        let decay = exp(-damping * omega * dt)
        let frequency = omega * sqrt(1 - damping * damping)
        let cosine = cos(frequency * dt), sine = sin(frequency * dt)
        isMoving = false
        for i in positions.indices {
            let target = playing ? bands[i] : 0
            let delta = positions[i] - target
            let slope = velocities[i] + damping * omega * delta
            let wave = playing ? delta * cosine + slope / frequency * sine : delta + slope * dt
            let derivative = playing ? slope * cosine - frequency * delta * sine : slope
            var offset = decay * wave
            var velocity = decay * (derivative - damping * omega * wave)
            if reducedMotion || (abs(offset) <= 0.0008 && abs(velocity) <= 0.0016) {
                offset = 0; velocity = 0
            } else { isMoving = true }
            positions[i] = target + offset; velocities[i] = velocity
        }
    }
}

public enum SpectrumFreshness {
    private static let silence = [Double](repeating: 0, count: 6)
    public static func apply(_ frame: SpectrumFrame, age: TimeInterval) -> SpectrumFrame {
        guard frame.mode == .processLoopback else { return frame }
        if age >= 0 && age <= 0.15 { return frame }
        var result = frame
        guard age.isFinite, age >= 0, age < 0.6 else {
            result.bands = silence; result.responseBands = silence
            return result
        }
        let t = (age - 0.15) / 0.45, gain = 1 - t * t * (3 - 2 * t)
        func decay(_ values: [Double]) -> [Double] { values.map { $0.isFinite ? min(1, max(0, $0)) * gain : 0 } }
        result.bands = decay(frame.bands); result.responseBands = decay(frame.responseBands)
        return result
    }
    public static func shouldRecover(wanted: Bool, mode: AudioCaptureMode, sampleAge: TimeInterval, sinceAttempt: TimeInterval) -> Bool {
        wanted && sinceAttempt >= 5 && (mode != .processLoopback || sampleAge >= 5)
    }
}
