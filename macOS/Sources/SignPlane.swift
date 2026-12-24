import CoreGraphics
import QuartzCore
import Foundation

// Vision corners and Core Animation both have a bottom-left origin here.
// Relative coordinates keep the geometry valid throughout a scroll.
struct SignPlane: Equatable {
    let bl: CGPoint, br: CGPoint, tr: CGPoint, tl: CGPoint
    let g: CGFloat, h: CGFloat

    init?(_ bottomLeft: CGPoint, _ bottomRight: CGPoint, _ topRight: CGPoint,
          _ topLeft: CGPoint, pixels: CGSize) {
        let points = [bottomLeft,bottomRight,topRight,topLeft]
        guard points.allSatisfy({ $0.x.isFinite && $0.y.isFinite }) else { return nil }
        let x = points.map { $0.x }, y = points.map { $0.y }
        let left = x.min()!, low = y.min()!
        let width = x.max()! - left, height = y.max()! - low
        guard width > 0, height > 0, width*pixels.width >= 18, height*pixels.height >= 8 else { return nil }
        func unit(_ p: CGPoint) -> CGPoint {
            CGPoint(x:(p.x-left)/width,y:(p.y-low)/height)
        }
        let a = unit(bottomLeft), b = unit(bottomRight), c = unit(topRight), d = unit(topLeft)
        let dw = width*pixels.width, dh = height*pixels.height
        // Avoid introducing wobble into horizontal text for OCR corner noise.
        let tilt = max(abs(a.y-b.y),abs(c.y-d.y))*dh
        let skew = max(abs(a.x-d.x),abs(b.x-c.x))*dw
        guard tilt > 2.5 || skew > 3.5,
              b.x-a.x > 0.60, c.x-d.x > 0.60, d.y-a.y > 0.14, c.y-b.y > 0.14,
              (d.y-a.y)*dh >= 6, (c.y-b.y)*dh >= 6, tilt < dw*0.9 else { return nil }
        let dx1 = b.x-c.x, dx2 = d.x-c.x, dx3 = a.x-b.x+c.x-d.x
        let dy1 = b.y-c.y, dy2 = d.y-c.y, dy3 = a.y-b.y+c.y-d.y
        let det = dx1*dy2 - dx2*dy1
        guard abs(det) > 0.075 else { return nil }
        let u = (dx3*dy2-dx2*dy3)/det, v = (dx1*dy3-dx3*dy1)/det
        guard abs(u) < 0.65, abs(v) < 0.65, 1+u+v > 0.45 else { return nil }
        bl = a; br = b; tr = c; tl = d; g = u; h = v
    }

    func rectified(_ size: CGSize) -> CGSize {
        func dist(_ a: CGPoint, _ b: CGPoint) -> CGFloat {
            hypot((a.x-b.x)*size.width,(a.y-b.y)*size.height)
        }
        return CGSize(width:(dist(bl,br)+dist(tl,tr))/2,height:(dist(bl,tl)+dist(br,tr))/2)
    }

    // Map local points in the glyph texture onto a subrectangle of the sign.
    // The texture can be narrower than the sign and includes transparent padding.
    func transform(_ size: CGSize, plane: CGSize, image: CGSize) -> CATransform3D {
        let w = max(0.01,plane.width), height = max(0.01,plane.height)
        let u = (1-image.width/w)/2, v = (1-image.height/height)/2
        let ax = (br.x*(1+g)-bl.x)*size.width, ay = (br.y*(1+g)-bl.y)*size.height
        let bx = (tl.x*(1+h)-bl.x)*size.width, by = (tl.y*(1+h)-bl.y)*size.height
        var m = CATransform3DIdentity
        m.m11 = ax/w; m.m12 = ay/w; m.m14 = g/w
        m.m21 = bx/height; m.m22 = by/height; m.m24 = h/height
        m.m41 = ax*u + bx*v + bl.x*size.width
        m.m42 = ay*u + by*v + bl.y*size.height
        m.m44 = 1+g*u+h*v
        return m
    }

    static func test() -> Bool {
        let size = CGSize(width:200,height:70)
        let a = CGPoint(x:0.03,y:0), b = CGPoint(x:0.97,y:0.32)
        let c = CGPoint(x:1,y:1), d = CGPoint(x:0,y:0.82)
        guard let q = SignPlane(a,b,c,d,pixels:size),
              SignPlane(.zero,CGPoint(x:1,y:0),CGPoint(x:1,y:1),CGPoint(x:0,y:1),pixels:size) == nil,
              SignPlane(a,a,a,a,pixels:size) == nil else { return false }
        let r = q.rectified(size), m = q.transform(size,plane:r,image:r)
        let corners = [(CGFloat(0),CGFloat(0),a),(r.width,0,b),(r.width,r.height,c),(0,r.height,d)]
        for (x,y,t) in corners {
            let z = x*m.m14 + y*m.m24 + m.m44
            let xp = (x*m.m11+y*m.m21+m.m41)/z
            let yp = (x*m.m12+y*m.m22+m.m42)/z
            if abs(xp-t.x*size.width) > 0.001 || abs(yp-t.y*size.height) > 0.001 { return false }
        }
        return true
    }
}
