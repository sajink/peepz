// Mock data shaped after the Google People API (names, emailAddresses, phoneNumbers,
// organizations, addresses, birthdays, biographies, memberships). Prototype only.

window.SEED = (() => {
  const groups = [
    { id: 'g-clients',   name: 'Clients',            hue: 212 },
    { id: 'g-suppliers', name: 'Suppliers',          hue: 158 },
    { id: 'g-board',     name: 'Board & advisors',   hue: 276 },
    { id: 'g-family',    name: 'Family',             hue: 24  },
    { id: 'g-meetup',    name: 'Kochi meetup 2026',  hue: 340 },
    { id: 'g-legal',     name: 'Legal & accounts',   hue: 48  },
  ];

  const rows = [
    // given, family, company, title, email, phone, groups, extras
    ['Anika', 'Rao', 'Halden Logistics', 'Head of Ops', 'anika.rao@haldenlog.com', '+91 98470 22134', ['g-clients'], { birthday: '1988-03-14', address: '14 Marine Drive, Kochi 682031' }],
    ['Tomás', 'Ferreira', 'Brightwater Foods', 'Procurement Lead', 'tomas@brightwaterfoods.pt', '+351 912 448 013', ['g-clients']],
    ['Meera', 'Nair', '', '', 'meera.nair@gmail.com', '+91 94460 11872', ['g-family'], { birthday: '1962-11-02' }],
    ['Jonah', 'Whitfield', 'Whitfield & Co', 'Partner', 'jonah@whitfieldco.law', '+44 20 7946 0321', ['g-legal', 'g-board']],
    ['Priya', 'Menon', 'Cardamom Labs', 'CTO', 'priya@cardamomlabs.io', '+91 99950 30411', ['g-meetup']],
    ['Lena', 'Vogt', 'Nordmark Packaging', 'Account Manager', 'l.vogt@nordmark-pack.de', '+49 151 2304 8812', ['g-suppliers']],
    ['Arjun', 'Pillai', 'Halden Logistics', 'Finance Controller', 'arjun.p@haldenlog.com', '', ['g-clients']],
    ['Sofia', 'Marchetti', 'Studio Marchetti', 'Founder', 'sofia@studiomarchetti.it', '+39 347 220 1190', []],
    ['Rahul', 'Krishnan', '', '', 'rahulk.84@outlook.com', '+91 90370 55620', ['g-meetup']],
    ['Hannah', 'Okafor', 'Greyline Capital', 'Investor', 'hannah@greyline.vc', '+1 415 555 0148', ['g-board']],
    ['Deepa', 'Varghese', 'Spice Route Exports', 'MD', 'deepa@spiceroute.in', '+91 98950 78231', ['g-suppliers', 'g-clients']],
    ['Owen', 'Tran', 'Brightwater Foods', 'Logistics', 'owen.tran@brightwaterfoods.pt', '', ['g-clients']],
    ['Fatima', 'Al-Sayed', 'Gulf Freight LLC', 'Sales Director', 'fatima@gulffreight.ae', '+971 50 118 2290', []],
    ['Kiran', 'Joseph', '', '', '', '+91 97440 31209', []],
    ['Elise', 'Moreau', 'Atelier Moreau', 'Designer', 'elise@ateliermoreau.fr', '+33 6 12 44 80 31', ['g-meetup']],
    ['Vikram', 'Shetty', 'Shetty Chartered Accts', 'CA', 'vikram@shettyca.in', '+91 98450 66120', ['g-legal']],
    ['Grace', 'Liang', 'Nordmark Packaging', 'Regional Head', 'grace.liang@nordmark-pack.de', '+49 151 7781 4420', ['g-suppliers']],
    ['Ammu', 'Nair', '', '', '', '+91 94471 09833', ['g-family']],
    ['Daniel', 'Brooks', 'Greyline Capital', 'Associate', 'daniel@greyline.vc', '', []],
    ['Nisha', 'Thomas', 'Cardamom Labs', 'Product', 'nisha@cardamomlabs.io', '+91 88480 44102', ['g-meetup']],
    ['Marcus', 'Hale', '', '', 'marcushale@proton.me', '', []],
    ['Ines', 'Carvalho', 'Brightwater Foods', 'Quality', 'ines.c@brightwaterfoods.pt', '+351 913 772 040', []],
    ['Sanjay', 'Gupta', 'Indus Paper Mills', 'Sales', 'sanjay.g@induspaper.co.in', '+91 98100 23377', ['g-suppliers']],
    ['Ruth', 'Abernathy', 'Whitfield & Co', 'Paralegal', 'ruth@whitfieldco.law', '+44 20 7946 0388', ['g-legal']],
    ['Thomas', 'Kurian', '', '', 'thomas.kurian@gmail.com', '+91 94950 61020', ['g-family']],
    ['Yuki', 'Tanaka', 'Hoshi Trading', 'Buyer', 'y.tanaka@hoshitrading.jp', '+81 90 4412 7701', ['g-clients']],
    ['Benjamin', 'Adeyemi', '', '', 'ben.adeyemi@gmail.com', '+234 803 555 0192', []],
    ['Lakshmi', 'Iyer', 'Cardamom Labs', 'Design', 'lakshmi@cardamomlabs.io', '', ['g-meetup']],
    ['Paul', 'Mathew', 'Mathew Builders', 'Owner', '', '+91 98460 00415', []],
    ['Chloé', 'Lambert', 'Atelier Moreau', 'Studio Manager', 'chloe@ateliermoreau.fr', '', []],
    // deliberate near-duplicates
    ['Anika', 'Rao', '', '', 'anika.rao@haldenlog.com', '+91 98470 22134', [], { notes: 'Met at Halden site visit' }],
    ['Tom', 'Ferreira', 'Brightwater', '', 'tomas.ferreira@gmail.com', '+351 912 448 013', []],
    ['Priya', 'Menon', 'Cardamom', 'CTO', 'priya.menon@gmail.com', '', []],
  ];

  // ~260 extra people so the list has some weight (the real account has ~3000).
  const FIRST = ['Aarav', 'Abel', 'Ada', 'Aditi', 'Akira', 'Alba', 'Amir', 'Ananya', 'Asha', 'Ben', 'Bianca', 'Carlos', 'Chen',
    'Clara', 'Dev', 'Diego', 'Divya', 'Eli', 'Emma', 'Esther', 'Farah', 'Felix', 'Gita', 'Hana', 'Hugo', 'Ibrahim', 'Ishaan',
    'Jai', 'Jia', 'Joel', 'Kavya', 'Kenji', 'Lara', 'Leo', 'Lina', 'Maya', 'Mina', 'Noah', 'Nora', 'Omar', 'Pia', 'Ravi',
    'Rhea', 'Rosa', 'Sam', 'Sara', 'Tara', 'Theo', 'Uma', 'Vera', 'Wen', 'Yara', 'Zane', 'Zoya'];
  const LAST = ['Abraham', 'Bhat', 'Castro', 'Das', 'Eapen', 'Fischer', 'George', 'Hegde', 'Ito', 'Jacob', 'Kapoor', 'Lopez',
    'Mehta', 'Nakamura', 'Oommen', 'Patel', 'Reddy', 'Silva', 'Thampi', 'Unni', 'Varma', 'Weber', 'Yadav', 'Zacharias'];
  const COS = ['', '', '', 'Halden Logistics', 'Brightwater Foods', 'Nordmark Packaging', 'Cardamom Labs', 'Greyline Capital',
    'Indus Paper Mills', 'Spice Route Exports', 'Hoshi Trading', 'Gulf Freight LLC', 'Tidewater Ports', 'Monsoon Media'];
  const GS = ['g-clients', 'g-suppliers', 'g-meetup', 'g-family', 'g-legal', 'g-board'];
  let n = 7;
  const rnd = () => (n = (n * 16807) % 2147483647) / 2147483647;
  const pick = (a) => a[Math.floor(rnd() * a.length)];
  for (let i = 0; i < 260; i++) {
    const g = pick(FIRST), f = pick(LAST), co = pick(COS);
    const dom = co ? co.toLowerCase().replace(/[^a-z]/g, '').slice(0, 12) + '.com' : 'gmail.com';
    const email = rnd() < 0.85 ? `${g}.${f}`.toLowerCase() + '@' + dom : '';
    const phone = rnd() < 0.75 ? `+91 9${Math.floor(rnd() * 9000 + 1000)} ${Math.floor(rnd() * 90000 + 10000)}` : '';
    rows.push([g, f, co, '', email, phone, rnd() < 0.35 ? [pick(GS)] : []]);
  }

  // Stand-in "photos": flat SVG portraits, so the prototype works offline.
  const svg = (w, h, body) => 'data:image/svg+xml,' + encodeURIComponent(
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${w} ${h}" width="${w * 4}" height="${h * 4}">${body}</svg>`);
  const portrait = (bg, skin, hair, shirt) => svg(100, 100,
    `<rect width="100" height="100" fill="${bg}"/><path d="M14 100c3-21 18-31 36-31s33 10 36 31z" fill="${shirt}"/>` +
    `<rect x="43" y="54" width="14" height="18" rx="6" fill="${skin}"/><ellipse cx="50" cy="43" rx="16" ry="19" fill="${skin}"/>` +
    `<path d="M33 45c-3-17 7-27 18-27s20 9 17 27c-3-10-8-14-17-14s-15 4-18 14z" fill="${hair}"/>`);
  const PHOTOS = {
    c001: portrait('#C9DDF2', '#B07A58', '#2B1D16', '#2F4A6B'),
    c004: portrait('#E4E1D6', '#E2B996', '#8A8F98', '#3A3F47'),
    c008: portrait('#F2D7CC', '#D9A57E', '#5A2E1C', '#1F1F24'),
    c010: portrait('#D7E8DC', '#7A4E35', '#1A1210', '#C25B3F'),
    c016: portrait('#E9E3F4', '#A86F4C', '#1C1714', '#F1F1F1'),
    c026: portrait('#F5E6C4', '#F0C9A8', '#1E1E22', '#4F6D5A'),
  };

  const typeFor = (v) => (/gmail|outlook|proton/.test(v) ? 'home' : 'work');
  const contacts = rows.map(([given, family, company, title, email, phone, gs, extra = {}], i) => ({
    id: 'c' + String(i + 1).padStart(3, '0'),
    given, family, company, title,
    emails: email ? [{ value: email, type: typeFor(email) }] : [],
    phones: phone ? [{ value: phone, type: 'mobile' }] : [],
    address: extra.address || '',
    birthday: extra.birthday || '',
    notes: extra.notes || '',
    groups: gs,
    photo: PHOTOS['c' + String(i + 1).padStart(3, '0')] || null,
  }));

  // Contacts that will arrive on the next "Check for new" pull.
  const incoming = [
    { id: 'n001', given: 'Rohan', family: 'Das', company: 'Halden Logistics', title: 'Warehouse Lead',
      emails: [{ value: 'rohan.das@haldenlog.com', type: 'work' }], phones: [{ value: '+91 97450 81120', type: 'mobile' }],
      address: '', birthday: '', notes: '', groups: [], photo: null },
    { id: 'n002', given: 'Amara', family: 'Okonkwo', company: '', title: '',
      emails: [{ value: 'amara.ok@gmail.com', type: 'home' }], phones: [],
      address: '', birthday: '', notes: '', groups: [], photo: null },
  ];

  // Pairs flagged as likely the same person, with the reason shown to the user.
  const duplicates = [
    { a: 'c001', b: 'c031', reason: 'Same email and phone' },
    { a: 'c002', b: 'c032', reason: 'Same phone, similar name' },
    { a: 'c005', b: 'c033', reason: 'Same name and company' },
  ];

  // Edits someone made directly in Google, found by the manual "Check Google" button.
  // `at` is when Google says the contact changed (People API metadata.sources[].updateTime).
  const day = 864e5, now = Date.now();
  const googleEdits = [
    { id: 'c004', field: 'title', value: 'Senior Partner', at: now - 3 * day },                         // no local edit → merges
    { id: 'c008', field: 'title', value: 'Creative Director', at: now - 2 * day },                      // you changed it too → conflict
    { id: 'c014', field: 'family', value: 'Joseph Mathew', at: now - 1 * day },                         // you changed it too → conflict
    { id: 'c014', field: 'phones', value: [{ value: '+91 97440 31299', type: 'mobile' }], at: now - day }, // only Google → merges
  ];
  // Deleted in Google. c013 has unpushed edits here (conflict); c027 has none (just goes).
  const googleDeletes = [{ id: 'c013', at: now - 4 * day }, { id: 'c027', at: now - 4 * day }];

  return { googleEdits, googleDeletes, portrait, groups, contacts, incoming, duplicates, lastPull: Date.now() - 1000 * 60 * 42 };
})();
