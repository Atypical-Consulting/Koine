//! Port of SemanticValidator.ValidateUniqueTypeNames (KOI0908 / KOI0102) as a core wasm module.
//!
//! ABI (the whole surface, default-deny):
//!   import  koine:host/log(ptr, len)           -- the ONLY host function the module may call
//!   export  memory, input(len) -> ptr          -- host writes the model view here
//!   export  analyze(len) -> out_len            -- runs the analyzer over the view
//!   export  output() -> ptr                    -- diagnostics, `code\tline\tcol\tmessage\n` lines
use std::cell::RefCell;
use std::collections::HashSet;
use std::fmt::Write;

#[link(wasm_import_module = "koine:host")]
extern "C" {
    fn log(ptr: *const u8, len: usize);
}

thread_local! {
    static IN: RefCell<Vec<u8>> = RefCell::new(Vec::new());
    static OUT: RefCell<String> = RefCell::new(String::new());
}

const RESERVED: [&str; 9] = ["List", "Set", "Map", "Range", "String", "Int", "Decimal", "Bool", "Instant"];

#[no_mangle]
pub extern "C" fn input(len: usize) -> *mut u8 {
    IN.with(|b| {
        let mut b = b.borrow_mut();
        b.resize(len, 0);
        b.as_mut_ptr()
    })
}

#[no_mangle]
pub extern "C" fn output() -> *const u8 {
    OUT.with(|o| o.borrow().as_ptr())
}

#[no_mangle]
pub extern "C" fn analyze(len: usize) -> usize {
    IN.with(|i| {
        OUT.with(|o| {
            let input = i.borrow();
            let view = std::str::from_utf8(&input[..len]).unwrap_or("");
            let mut out = o.borrow_mut();
            out.clear();
            let mut seen: HashSet<&str> = HashSet::new();
            let mut count = 0usize;
            for line in view.split('\n').filter(|l| !l.is_empty()) {
                let f: Vec<&str> = line.split('\t').collect();
                match f[0] {
                    "C" => seen.clear(),
                    "T" => {
                        if RESERVED.contains(&f[1]) {
                            let _ = writeln!(out, "KOI0908\t{}\t{}\t'{}' is a reserved built-in type name and cannot name a type", f[3], f[4], f[1]);
                            count += 1;
                        }
                        if f[2] != "Aggregate" && !seen.insert(f[1]) {
                            let _ = writeln!(out, "KOI0102\t{}\t{}\tduplicate type '{}'", f[3], f[4], f[1]);
                            count += 1;
                        }
                    }
                    "S" => {
                        if !seen.insert(f[1]) {
                            let _ = writeln!(out, "KOI0102\t{}\t{}\tservice '{}' collides with a type or service of the same name", f[2], f[3], f[1]);
                            count += 1;
                        }
                    }
                    _ => {}
                }
            }
            let msg = format!("unique-type-names: {count} diagnostic(s)");
            unsafe { log(msg.as_ptr(), msg.len()) };
            out.len()
        })
    })
}
