import AppKit

// Generate the .icns source set from the app's two overlapping speech cards.
let dest = URL(fileURLWithPath:CommandLine.arguments[1],isDirectory:true)
for size in [16,32,128,256,512] {
    for scale in [1,2] {
        let px = size * scale
        let bitmap = NSBitmapImageRep(bitmapDataPlanes:nil,pixelsWide:px,pixelsHigh:px,bitsPerSample:8,
            samplesPerPixel:4,hasAlpha:true,isPlanar:false,colorSpaceName:.deviceRGB,bytesPerRow:0,bitsPerPixel:0)!
        let canvas = NSGraphicsContext(bitmapImageRep:bitmap)!
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = canvas
        let ctx = canvas.cgContext
        ctx.scaleBy(x:CGFloat(px)/1024,y:CGFloat(px)/1024)
        func color(_ rgb:Int)->NSColor {
            NSColor(srgbRed:CGFloat(rgb>>16)/255,green:CGFloat((rgb>>8)&255)/255,
                    blue:CGFloat(rgb&255)/255,alpha:1)
        }
        func rect(_ x:Int,_ y:Int,_ w:Int,_ h:Int,_ rad:CGFloat,_ rgb:Int) {
            color(rgb).setFill()
            NSBezierPath(roundedRect:NSRect(x:x,y:y,width:w,height:h),xRadius:CGFloat(rad),yRadius:CGFloat(rad)).fill()
        }
        rect(59,59,906,906,210,0x210d32)
        rect(168,361,514,432,81,0xddea30)
        rect(355,208,510,436,86,0x210d32)
        rect(389,240,462,371,60,0xf7efff)
        rect(243,653,335,54,24,0x210d32)
        rect(243,524,79,56,22,0x210d32)
        let style:[NSAttributedString.Key:Any] = [.font:NSFont.systemFont(ofSize:322,weight:.bold),.foregroundColor:color(0x210d32)]
        let glyph = NSAttributedString(string:"A",attributes:style)
        glyph.draw(at:NSPoint(x:620-glyph.size().width/2,y:429-glyph.size().height/2))
        canvas.flushGraphics()
        NSGraphicsContext.restoreGraphicsState()
        let name = "icon_\(size)x\(size)" + (scale == 2 ? "@2x" : "") + ".png"
        try bitmap.representation(using:.png,properties:[:])!.write(to:dest.appendingPathComponent(name))
    }
}
