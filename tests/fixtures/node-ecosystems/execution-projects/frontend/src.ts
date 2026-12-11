import { createElement } from 'react';
import { createRoot } from 'react-dom/client';

const container = document.getElementById('app');
if (container) createRoot(container).render(createElement('h1', null, 'Node workflow'));
