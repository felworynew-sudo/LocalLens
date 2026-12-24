import Foundation
import CoreGraphics

// For textured surfaces only. Work on one small word after the first drawing.
// The retained image contains the repaired strokes, not an opaque rectangle.
enum InkRepair {
    static func make(_ pixels: LensPixels, box: CGRect, ink: InkSample) -> CGImage? {
        guard box.width > 0, box.height > 0, box.width*box.height <= 65536,
              box.minX >= 0, box.minY >= 0, box.maxX <= CGFloat(pixels.width),
              box.maxY <= CGFloat(pixels.height) else { return nil }
        let w = Int(box.width), h = Int(box.height)
        let ox = Int(box.minX), oy = Int(box.minY)
        guard w > 0, h > 0 else { return nil }
        let fg = ink.foreground, bg = ink.background
        let br = Int((bg >> 16) & 255), bgreen = Int((bg >> 8) & 255), bb = Int(bg & 255)
        let vr = Int((fg >> 16) & 255) - br
        let vg = Int((fg >> 8) & 255) - bgreen
        let vb = Int(fg & 255) - bb
        let contrast = vr*vr + vg*vg + vb*vb
        guard contrast > 600 else { return nil }
        let stride = w + 2
        var mask = [UInt8](repeating:0,count:stride*(h+2))
        var solid = 0
        for y in 0..<h {
            for x in 0..<w {
                let c = pixels.rgb(ox+x,oy+y)
                let r = Int((c >> 16) & 255)-br, g = Int((c >> 8) & 255)-bgreen, b = Int(c & 255)-bb
                let dot = r*vr + g*vg + b*vb
                guard dot*10 > contrast, dot*dot*2 >= (r*r+g*g+b*b)*contrast else { continue }
                let index = (y+1)*stride+x+1
                if dot*10 >= contrast*4 {
                    mask[index] = 2
                    solid += 1
                } else { mask[index] = 1 }
            }
        }
        guard solid > 2, solid*5 < w*h*4 else { return nil }
        // Include anti-aliasing only next to a confirmed stroke.
        for y in 0..<h {
            for x in 0..<w {
                let i = (y+1)*stride+x+1
                if mask[i] == 1 && mask[i-1] != 2 && mask[i+1] != 2 &&
                    mask[i-stride] != 2 && mask[i+stride] != 2 { mask[i] = 0 }
            }
        }
        var rgba = [UInt8](repeating:0,count:w*h*4)
        let steps = [(1,0),(-1,0),(0,1),(0,-1)]
        for y in 0..<h {
            for x in 0..<w {
                guard mask[(y+1)*stride+x+1] != 0 else { continue }
                var weight = 0, red = 0, green = 0, blue = 0
                for (dx,dy) in steps {
                    for d in 1...8 {
                        let u = x+d*dx, v = y+d*dy
                        guard u >= -1, u <= w, v >= -1, v <= h else { break }
                        if mask[(v+1)*stride+u+1] != 0 { continue }
                        guard ox+u >= 0, oy+v >= 0, ox+u < pixels.width, oy+v < pixels.height else { break }
                        let c = pixels.rgb(ox+u,oy+v)
                        let k = 256/(d*d)
                        red += Int((c >> 16) & 255)*k
                        green += Int((c >> 8) & 255)*k
                        blue += Int(c & 255)*k
                        weight += k
                        break
                    }
                }
                let i = (y*w+x)*4
                rgba[i] = UInt8(weight > 0 ? red/weight : br)
                rgba[i+1] = UInt8(weight > 0 ? green/weight : bgreen)
                rgba[i+2] = UInt8(weight > 0 ? blue/weight : bb)
                rgba[i+3] = 255
            }
        }
        guard let provider = CGDataProvider(data:Data(rgba) as CFData) else { return nil }
        return CGImage(width:w,height:h,bitsPerComponent:8,bitsPerPixel:32,bytesPerRow:w*4,
            space:CGColorSpaceCreateDeviceRGB(),
            bitmapInfo:CGBitmapInfo(rawValue:CGImageAlphaInfo.premultipliedLast.rawValue),
            provider:provider,decode:nil,shouldInterpolate:false,intent:.defaultIntent)
    }
}
