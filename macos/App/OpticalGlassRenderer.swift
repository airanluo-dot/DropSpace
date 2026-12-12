import Foundation
import Synchronization
import Metal
import QuartzCore
import CoreMedia
import CoreVideo
@preconcurrency import ScreenCaptureKit
import DropSpaceCore

enum OpticalGlassError: Error { case noDevice, shader, texture, encoding }

/// Memory layout is shared with OpticalUniforms in OpticalGlass.metal.
struct OpticalGlassUniforms: Equatable, Sendable {
    var size: SIMD4<Float>
    var shape: SIMD4<Float>
    var optics: SIMD4<Float>
    var crop: SIMD4<Float>

    init(crop: OpticalGlassCrop, appearance: IslandAppearanceSettings, radius: CGFloat, expanded: CGFloat) {
        let scale = Float(crop.scale)
        let width = Float(appearance.liquidGlassRefractionWidth / 100)
        let ink: Float = appearance.glassStyle == .glass ? 0 : appearance.glassStyle == .invertedInk ? -1 : 1
        size = .init(Float(crop.outputSize.width), Float(crop.outputSize.height),
                     Float(crop.sourceSize.width), Float(crop.sourceSize.height))
        shape = .init(Float(radius) * scale, scale, Float(appearance.liquidGlassBlur) * scale,
                      1 + (width - 1) * Float(min(1, max(0, expanded))))
        optics = .init(Float(appearance.liquidGlassRefraction / 100), Float(appearance.liquidGlassDispersion / 100),
                       Float(appearance.liquidGlassDarkOverlay / 100), ink)
        self.crop = .init(Float(crop.origin.x), Float(crop.origin.y), 0, 0)
    }
}

/// ScreenCaptureKit invokes output on this serial queue. All GPU submission,
/// surface references and the one retained frame live there, away from AppKit.
/// The main actor only owns the attached layer and requests updates/retirement.
final class OpticalGlassRenderer: NSObject, SCStreamOutput, SCStreamDelegate, @unchecked Sendable {
    let queue = DispatchQueue(label: "DropSpace.OpticalGlass", qos: .userInteractive)
    private let device: any MTLDevice
    private let layer: CAMetalLayer
    private let failed: @MainActor @Sendable () -> Void
    private var parameters: OpticalGlassUniforms
    private var pipeline: OpticalPipeline?
    private var latest: CVPixelBuffer?
    // The frame queue can contain older notifications when the user turns
    // off capture. Retire them immediately, ahead of serial GPU cleanup.
    private let accepting = Atomic(true)
    private var stopped = false

    init(device: any MTLDevice, layer: CAMetalLayer, uniforms: OpticalGlassUniforms,
         failed: @escaping @MainActor @Sendable () -> Void) {
        self.device = device; self.layer = layer; self.parameters = uniforms; self.failed = failed
        super.init()
    }

    func stream(_ stream: SCStream, didStopWithError error: any Error) {
        queue.async { self.finish(failed: true) }
    }

    func stream(_ stream: SCStream, didOutputSampleBuffer sampleBuffer: CMSampleBuffer, of type: SCStreamOutputType) {
        guard accepting.load(ordering: .acquiring), type == .screen, sampleBuffer.isValid,
              let attachments = CMSampleBufferGetSampleAttachmentsArray(sampleBuffer, createIfNecessary: false)
                as? [[SCStreamFrameInfo: Any]], let value = attachments.first?[.status] as? Int,
              let status = SCFrameStatus(rawValue: value) else { return }
        if status == .idle || status == .started && sampleBuffer.imageBuffer == nil { return }
        guard status == .complete || status == .started, let image = sampleBuffer.imageBuffer,
              CVPixelBufferGetWidth(image) == Int(parameters.size.z),
              CVPixelBufferGetHeight(image) == Int(parameters.size.w) else {
            finish(failed: true)
            return
        }
        latest = image
        draw(image)
    }

    func update(_ value: OpticalGlassUniforms) {
        queue.async {
            guard self.accepting.load(ordering: .acquiring), self.parameters != value else { return }
            self.parameters = value
            if let image = self.latest { self.draw(image) }
        }
    }
    func stop() {
        accepting.store(false, ordering: .releasing)
        queue.async { self.finish(failed: false) }
    }
    private func finish(failed wasFailure: Bool) {
        guard !stopped else { return }
        accepting.store(false, ordering: .releasing)
        stopped = true; latest = nil
        pipeline?.retire(); pipeline = nil
        if wasFailure { Task { @MainActor [failed] in failed() } }
    }
    private func draw(_ image: CVPixelBuffer) {
        do {
            if pipeline == nil { pipeline = try OpticalPipeline(device: device) }
            guard accepting.load(ordering: .acquiring) else { return }
            try pipeline?.draw(image, layer: layer, uniforms: parameters) { [weak self] in
                self?.queue.async { [weak self] in self?.finish(failed: true) }
            }
        } catch { finish(failed: true) }
    }
}

/// Retain the CVMetalTexture wrapper and its IOSurface-backed owner until Metal
/// has finished reading it. No CPU copy, pixel mapping, or intermediate file.
private final class OpticalFrame: @unchecked Sendable {
    let image: CVPixelBuffer
    let reference: CVMetalTexture
    init(_ image: CVPixelBuffer, reference: CVMetalTexture) {
        self.image = image
        self.reference = reference
    }
}

private final class OpticalPipeline {
    private let device: any MTLDevice
    private let commands: any MTLCommandQueue
    private let cache: CVMetalTextureCache
    private let blur: any MTLRenderPipelineState
    private let lens: any MTLRenderPipelineState
    private var horizontal: (any MTLTexture)?
    private var vertical: (any MTLTexture)?
    private let available = DispatchSemaphore(value: 2)

    init(device: any MTLDevice) throws {
        self.device = device
        guard let commands = device.makeCommandQueue() else { throw OpticalGlassError.noDevice }
        self.commands = commands
        let library = try device.makeDefaultLibrary(bundle: .main)
        func program(_ name: String) throws -> any MTLRenderPipelineState {
            guard let vertex = library.makeFunction(name: "opticalVertex"),
                  let fragment = library.makeFunction(name: name) else { throw OpticalGlassError.shader }
            let descriptor = MTLRenderPipelineDescriptor()
            descriptor.vertexFunction = vertex
            descriptor.fragmentFunction = fragment
            descriptor.colorAttachments[0].pixelFormat = .bgra8Unorm
            return try device.makeRenderPipelineState(descriptor: descriptor)
        }
        blur = try program("opticalBlur")
        lens = try program("opticalLens")
        var textureCache: CVMetalTextureCache?
        guard CVMetalTextureCacheCreate(nil, nil, device, nil, &textureCache) == kCVReturnSuccess,
              let textureCache else { throw OpticalGlassError.texture }
        cache = textureCache
    }

    func retire() {
        horizontal = nil; vertical = nil
        CVMetalTextureCacheFlush(cache, 0)
    }

    func draw(_ image: CVPixelBuffer, layer: CAMetalLayer, uniforms: OpticalGlassUniforms,
              failed: @escaping @Sendable () -> Void) throws {
        guard available.wait(timeout: .now()) == .success else { return }
        var committed = false
        defer { if !committed { available.signal() } }

        let width = CVPixelBufferGetWidth(image), height = CVPixelBufferGetHeight(image)
        var ref: CVMetalTexture?
        guard CVMetalTextureCacheCreateTextureFromImage(nil, cache, image, nil, .bgra8Unorm, width, height, 0, &ref) == kCVReturnSuccess,
              let ref, let source = CVMetalTextureGetTexture(ref) else { throw OpticalGlassError.texture }
        guard let drawable = layer.nextDrawable(), let command = commands.makeCommandBuffer() else { throw OpticalGlassError.encoding }
        var input = source
        var values = uniforms
        func render(_ shader: any MTLRenderPipelineState, to destination: any MTLTexture) throws {
            let pass = MTLRenderPassDescriptor()
            pass.colorAttachments[0].texture = destination
            pass.colorAttachments[0].loadAction = .dontCare
            pass.colorAttachments[0].storeAction = .store
            guard let encoder = command.makeRenderCommandEncoder(descriptor: pass) else { throw OpticalGlassError.encoding }
            encoder.setRenderPipelineState(shader)
            encoder.setFragmentTexture(input, index: 0)
            encoder.setFragmentBytes(&values, length: MemoryLayout<OpticalGlassUniforms>.stride, index: 0)
            encoder.drawPrimitives(type: .triangle, vertexStart: 0, vertexCount: 3)
            encoder.endEncoding()
            input = destination
        }
        if values.shape.z > 0 {
            if horizontal == nil {
                let descriptor = MTLTextureDescriptor.texture2DDescriptor(pixelFormat: .bgra8Unorm,
                    width: width, height: height, mipmapped: false)
                descriptor.storageMode = .private
                descriptor.usage = [.shaderRead, .renderTarget]
                horizontal = device.makeTexture(descriptor: descriptor)
                vertical = device.makeTexture(descriptor: descriptor)
            }
            guard let horizontal, let vertical else { throw OpticalGlassError.texture }
            values.crop.z = 1; values.crop.w = 0
            try render(blur, to: horizontal)
            values.crop.z = 0; values.crop.w = 1
            try render(blur, to: vertical)
        }
        try render(lens, to: drawable.texture)
        let frame = OpticalFrame(image, reference: ref)
        command.addCompletedHandler { [available, frame] result in
            withExtendedLifetime(frame) { _ = available.signal() }
            if result.status == .error { failed() }
        }
        command.present(drawable)
        command.commit()
        committed = true
    }
}
